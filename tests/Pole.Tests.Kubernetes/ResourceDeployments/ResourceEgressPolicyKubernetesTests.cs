// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Application.Kubernetes;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Application.Kubernetes;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.ResourceGroups.Domain;
using Pole.ResultType;
using Pole.Testing;
using Pole.Testing.Kubernetes;
using Pole.Tests.Kubernetes.Infrastructure;
using Pole.Workloads;
using Xunit;

namespace Pole.Tests.Kubernetes.ResourceDeployments;

[Trait("Layer", "Kubernetes")]
[Trait("Concern", "Feature")]
[Trait("Scope", "SingleCluster")]
[Trait("Feature", "ResourceDeployments")]
public sealed class ResourceEgressPolicyKubernetesTests : KubernetesIntegrationTestBase
{
    private const string TenantId = "507f1f77bcf86cd799439011";
    private const string ResourceId = "507f1f77bcf86cd799439012";
    private const string GroupId = "507f1f77bcf86cd799439013";
    private const string ScopeId = "507f1f77bcf86cd799439014";
    private const string CellId = "507f1f77bcf86cd799439015";
    private const string TargetId = "507f1f77bcf86cd799439016";
    private const string DeploymentId = "507f1f77bcf86cd799439017";
    private const string KubernetesApiHost = "kubernetes.default.svc.cluster.local";
    private const int KubeletPort = 10250;
    private readonly KubernetesClusterFixture clusterFixture;

    public ResourceEgressPolicyKubernetesTests(KubernetesClusterFixture fixture) : base(fixture) =>
        clusterFixture = fixture;

    [KubernetesFact]
    public async Task BaselineAndDeploymentPolicies_AllowOnlyDnsPeersAndConfiguredDestinations()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var ct = timeout.Token;
        await using var outside = new OutsideNamespace(clusterFixture);
        await outside.InitializeAsync();
        var cell = RuntimeCellFactory.Create(
            TenantId,
            GroupId,
            ScopeId,
            TargetId,
            NamespaceName,
            new RuntimeCellFactory.CreateOptions(CellId, DateTime.UtcNow));
        var existing = await Kubernetes.CoreV1.ReadNamespaceAsync(NamespaceName, cancellationToken: ct);
        foreach (var label in RuntimeCellNamespaceManifestBuilder.Build(cell).Metadata.Labels)
            existing.Metadata.Labels[label.Key] = label.Value;
        await Kubernetes.CoreV1.ReplaceNamespaceAsync(existing, NamespaceName, cancellationToken: ct);

        var deploymentLabels = new Dictionary<string, string>
        {
            ["vpole.cloud/tenant-id"] = TenantId,
            ["vpole.cloud/runtime-cell-id"] = CellId,
            ["vpole.cloud/resource-deployment-id"] = DeploymentId,
        };
        var storageLabels = new Dictionary<string, string> { ["app"] = "storage" };
        await CreatePodAsync("client", deploymentLabels, null, NamespaceName, ct);
        var member = await CreatePodAsync("member", deploymentLabels, 5432, NamespaceName, ct);
        var neighbour = await CreatePodAsync("neighbour", new Dictionary<string, string>(), 5432, NamespaceName, ct);
        var storage = await CreatePodAsync("storage", storageLabels, 9000, outside.Name, ct);
        var other = await CreatePodAsync("other", new Dictionary<string, string>(), 9000, outside.Name, ct);
        // Keeps ingress open in the cell, so that every denial below comes from an egress policy.
        await Kubernetes.NetworkingV1.CreateNamespacedNetworkPolicyAsync(
            new V1NetworkPolicy
            {
                Metadata = new V1ObjectMeta { Name = "test-allow-ingress" },
                Spec = new V1NetworkPolicySpec
                {
                    PodSelector = new V1LabelSelector(),
                    PolicyTypes = ["Ingress"],
                    Ingress = [new V1NetworkPolicyIngressRule()],
                },
            },
            NamespaceName,
            cancellationToken: ct);
        var ownNode = (await Kubernetes.CoreV1.ReadNamespacedPodAsync("client", NamespaceName, cancellationToken: ct))
            .Status.HostIP;
        var nodes = await Kubernetes.CoreV1.ListNodeAsync(cancellationToken: ct);
        var kubelets = nodes.Items
            .Select(node => node.Status.Addresses.First(address => address.Type == "InternalIP").Address)
            .OrderBy(address => address == ownNode ? 0 : 1)
            .Take(2)
            .Select(address => (address, KubeletPort));
        (string Host, int Port)[] addresses =
        [
            (member, 5432), (neighbour, 5432), (storage, 9000), (other, 9000), (KubernetesApiHost, 443), .. kubelets,
        ];
        await ExpectAsync(addresses, ct);

        var provider = new FixedKubernetesClientProvider(Kubernetes);
        var baseline = new KubernetesRuntimeCellNamespaceManager(provider);
        Assert.IsType<Unit>((await baseline.EnsureCreatedAsync(cell, ct)).Value);
        await ExpectAsync([], ct);
        await WaitForAsync(["nslookup", KubernetesApiHost], succeeds: true, ct);

        var api = await KubernetesApiEndpoints.ReadAsync(Kubernetes, ct);
        var deployment = Deployment();
        var subject = new KubernetesResourceEgressPolicyManager(
            new KubernetesResourcePolicyWriter(
                (_, _) => Task.FromResult<ResourceDeployment?>(deployment),
                (_, _) => Task.FromResult<LookupDeploymentTargetOutcome>(Target(api, outside.Name, storageLabels)),
                async (_, cancellationToken) =>
                {
                    Assert.IsType<Unit>((await baseline.EnsureCreatedAsync(cell, cancellationToken)).Value);
                    return new RuntimeCellIngressBaselineReady();
                },
                provider),
            provider,
            TimeProvider.System);
        await ApplyAsync(ResourceEgressRules.None);
        await ExpectAsync([], ct);

        await ApplyAsync(
            new ResourceEgressRules(
                [NetworkPort.Create(5432)],
                [DeploymentTargetNetworkDestinationsDto.KubernetesApiName],
                [DeploymentTargetNetworkDestinationsDto.BackupStorageName],
                InternetAccess: false));
        // The API is reached by its Service name, which proves DNS and the endpoint addresses behind the Service.
        await ExpectAsync([(member, 5432), (storage, 9000), (KubernetesApiHost, 443)], ct);

        // Every address in a lab cluster is private, so internet access alone opens none of them.
        await ApplyAsync(ResourceEgressRules.None with { InternetAccess = true });
        var policies
            = await Kubernetes.NetworkingV1.ListNamespacedNetworkPolicyAsync(NamespaceName, cancellationToken: ct);
        Assert.Contains(
            policies.Items.SelectMany(policy => policy.Spec.Egress ?? []).SelectMany(rule => rule.To ?? []),
            peer => peer.IpBlock?.Cidr == "0.0.0.0/0");
        await ExpectAsync([], ct);

        var late = await Kubernetes.NetworkingV1.ReadNamespacedNetworkPolicyAsync(
            $"pole-egress-{DeploymentId}",
            NamespaceName,
            cancellationToken: ct);
        Assert.NotEmpty(late.Spec.Egress);
        deployment = deployment.RequestDeletion(DateTime.UtcNow.AddSeconds(1));
        await ApplyAsync(null);
        await ExpectAsync([], ct);

        // The pods of the deployment still run, so only the baseline keeps their traffic closed from here on.
        var remover = new KubernetesResourcePolicyRemover(
            async (_, cancellationToken) =>
            {
                Assert.IsType<Unit>((await baseline.EnsureCreatedAsync(cell, cancellationToken)).Value);
                return new RuntimeCellIngressBaselineReady();
            },
            provider);
        Assert.IsType<ResourcePoliciesRemoved>(
            (await remover.InvokeAsync(Identity(), ResourcePlacementState.Ready, ct)).Value);
        // A replace that was on its way during the deletion names the removed object and must not create it again.
        await Assert.ThrowsAsync<HttpOperationException>(() =>
            Kubernetes.NetworkingV1.ReplaceNamespacedNetworkPolicyAsync(
                late,
                late.Metadata.Name,
                NamespaceName,
                cancellationToken: ct));
        var remaining
            = await Kubernetes.NetworkingV1.ListNamespacedNetworkPolicyAsync(NamespaceName, cancellationToken: ct);
        Assert.Equal(
            ["pole-default-deny-egress", "pole-default-deny-ingress", "test-allow-ingress"],
            remaining.Items.Select(policy => policy.Metadata.Name).Order(StringComparer.Ordinal));
        await ExpectAsync([], ct);
        return;

        ResourcePolicyIdentity Identity() => new(
            TenantId,
            ResourceTypeId.Create("pole/postgres"),
            ResourceId,
            DeploymentId,
            CellId,
            TargetId,
            NamespaceName,
            deployment.DesiredGeneration,
            TargetWorkloadConfigurationRevision: 1);

        async Task ApplyAsync(ResourceEgressRules? rules)
        {
            await WriteAsync(rules);
            // Only a real API server shows whether its stored form of a correct policy still counts as correct.
            var written = await VersionAsync();
            for (var i = 0; i < 2; i++)
                await WriteAsync(rules);
            Assert.Equal(written, await VersionAsync());
        }

        async Task<(string, long?, string)> VersionAsync()
        {
            var policy = await Kubernetes.NetworkingV1.ReadNamespacedNetworkPolicyAsync(
                $"pole-egress-{DeploymentId}",
                NamespaceName,
                cancellationToken: ct);
            return (policy.Metadata.Uid, policy.Metadata.Generation, policy.Metadata.ResourceVersion);
        }

        async Task WriteAsync(ResourceEgressRules? rules) => Assert.IsType<ResourceEgressPolicyApplied>(
            (await subject.InvokeAsync(new ResourceEgressPolicyRequest(Identity(), rules), ct)).Value);

        async Task ExpectAsync(IReadOnlyCollection<(string Host, int Port)> reachable, CancellationToken token)
        {
            foreach (var address in addresses)
                await WaitForAsync(
                    ["nc", "-z", "-w", "2", address.Host, address.Port.ToString()],
                    reachable.Contains(address),
                    token);
        }
    }

    private async Task<string> CreatePodAsync(
        string name,
        Dictionary<string, string> labels,
        int? port,
        string podNamespace,
        CancellationToken ct)
    {
        var command = port is { } number
            ? $"mkdir -p /tmp/www; echo pole-network-test >/tmp/www/index.html; exec httpd -f -p {number} -h /tmp/www"
            : "exec sleep 600";
        await Kubernetes.CoreV1.CreateNamespacedPodAsync(
            new V1Pod
            {
                Metadata = new V1ObjectMeta { Name = name, Labels = labels },
                Spec = new V1PodSpec
                {
                    RestartPolicy = "Never",
                    AutomountServiceAccountToken = false,
                    SecurityContext = RestrictedPodSecurity.Pod(userId: 65532),
                    Containers =
                    [
                        new V1Container
                        {
                            Name = "probe",
                            Image = "busybox:1.37.0",
                            SecurityContext = RestrictedPodSecurity.Container(readOnlyRootFilesystem: false),
                            Command = ["sh", "-c", command],
                            Resources = new V1ResourceRequirements
                            {
                                Requests = new Dictionary<string, ResourceQuantity>
                                {
                                    ["cpu"] = new("10m"), ["memory"] = new("8Mi"),
                                },
                                Limits = new Dictionary<string, ResourceQuantity>
                                {
                                    ["cpu"] = new("100m"), ["memory"] = new("32Mi"),
                                },
                            },
                        },
                    ],
                },
            },
            podNamespace,
            cancellationToken: ct);
        var deadline = DateTime.UtcNow.AddMinutes(1);
        while (DateTime.UtcNow < deadline)
        {
            var pod = await Kubernetes.CoreV1.ReadNamespacedPodAsync(name, podNamespace, cancellationToken: ct);
            if (pod.Status?.PodIP is { Length: > 0 } ip &&
                pod.Status.ContainerStatuses?.All(container => container.Ready) == true)
                return ip;
            await Task.Delay(500, ct);
        }

        throw await CreateTimeoutExceptionAsync($"Pod {name} did not become ready.");
    }

    private async Task WaitForAsync(
        string[] command,
        bool succeeds,
        CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(25);
        var consecutive = 0;
        while (DateTime.UtcNow < deadline)
        {
            // Exec transport failures propagate; only the command's exit status measures traffic.
            var exitCode = await Kubernetes.NamespacedPodExecAsync(
                "client",
                NamespaceName,
                "probe",
                command,
                false,
                (
                    _, stdout,
                    stderr) => Task.WhenAll(stdout.CopyToAsync(Stream.Null, ct), stderr.CopyToAsync(Stream.Null, ct)),
                ct);
            consecutive = exitCode == 0 == succeeds ? consecutive + 1 : 0;
            if (consecutive >= (succeeds ? 1 : 2))
                return;
            await Task.Delay(300, ct);
        }

        throw await CreateTimeoutExceptionAsync($"Expected '{string.Join(' ', command)}' succeeds={succeeds}.");
    }

    private ResourceDeployment Deployment() => ResourceDeploymentFactory.Create(
        TenantId,
        ResourceTypeId.Create("pole/postgres"),
        ResourceId,
        GroupId,
        ScopeId,
        ResolvedResourcePlacement.Create(
            CellId,
            TargetId,
            NamespaceName,
            1,
            1,
            null,
            null,
            KubernetesComputeTestData.Compute(),
            DateTime.UtcNow),
        ResourcePlacementCapability.SingleTarget,
        true,
        ResourceDeploymentFactory.DefaultOptions with
        {
            Id = DeploymentId,
            CreatedAtUtc = DateTime.UtcNow,
        });

    private static DeploymentTargetLookupDto Target(
        KubernetesApiEndpoints api,
        string storageNamespace,
        Dictionary<string, string> storageLabels) => new(
        TargetId,
        "Target",
        "cluster",
        "InCluster",
        1,
        new DeploymentTargetWorkloadConfigurationLookupDto(
            1,
            Ingress: null,
            new DeploymentTargetNetworkSourcesDto(ImmutableDictionary<string, DeploymentTargetNetworkSourceDto>.Empty),
            new DeploymentTargetNetworkDestinationsDto(
                ImmutableDictionary<string, DeploymentTargetNetworkDestinationDto>.Empty
                    .Add(
                        DeploymentTargetNetworkDestinationsDto.KubernetesApiName,
                        new DeploymentTargetCidrNetworkDestinationDto(api.Cidrs, [api.Port]))
                    .Add(
                        DeploymentTargetNetworkDestinationsDto.BackupStorageName,
                        new DeploymentTargetPodNetworkDestinationDto(
                            storageNamespace,
                            storageLabels.ToImmutableDictionary(),
                            [9000])))),
        1,
        true,
        true,
        false,
        "Healthy",
        TechnicalName: "test-target",
        NetworkPolicy: new DeploymentTargetNetworkPolicyDto(
            NetworkPolicyEnforcementStatus.Supported,
            NetworkPolicyReadiness.EnforcementAttested,
            NetworkPolicyReason.OperatorAttestedSupported,
            DateTime.UtcNow,
            NetworkPolicyEvidenceSource.OperatorAttestation,
            OverrideEnabled: false,
            EnforcedFromPodStart: false));

    private sealed class OutsideNamespace(
        KubernetesClusterFixture outsideFixture
    ) : KubernetesIntegrationTestBase(outsideFixture), IAsyncDisposable
    {
        public string Name => NamespaceName;

        ValueTask IAsyncDisposable.DisposeAsync() => new(base.DisposeAsync());
    }
}
