// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using k8s;
using k8s.Models;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Application.Kubernetes;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Testing.Kubernetes;
using Xunit;

namespace Pole.Tests.Integration.ResourceDeployments;

public sealed class ResourceEgressPolicyTests
{
    private const string TenantId = "507f1f77bcf86cd799439011";
    private const string RuntimeCellId = "507f1f77bcf86cd799439015";
    private const string TargetId = "507f1f77bcf86cd799439016";
    private const string DeploymentId = "507f1f77bcf86cd799439017";
    private const string Namespace = "pole-egress-test";
    private static readonly ResourceTypeId ResourceType = ResourceTypeId.Create("pole/postgres");
    private const string PolicyName = $"pole-egress-{DeploymentId}";

    private static readonly ResourceEgressRules DatabaseRules = new(
        [NetworkPort.Create(5432)],
        [DeploymentTargetNetworkDestinationsDto.KubernetesApiName],
        [DeploymentTargetNetworkDestinationsDto.BackupStorageName], InternetAccess: false);

    private readonly FakeKubernetesApi _api = new FakeKubernetesApi().AddNamespace(Namespace);
    private long _targetRevision = 1;
    private ResourceDeployment _deployment = Deployment();

    private DeploymentTargetNetworkDestinationsDto _destinations = Destinations(
        (DeploymentTargetNetworkDestinationsDto.KubernetesApiName, new DeploymentTargetCidrNetworkDestinationDto(
            ["192.0.2.10/32", "192.0.2.11/32"],
            [6443])));

    [Fact]
    public async Task Apply_OpensOnlyOwnPodsAndConfiguredDestinations()
    {
        Assert.IsType<ResourceEgressPolicyApplied>((await ReconcileAsync(DatabaseRules)).Value);

        var spec = Policy().Spec;
        Assert.Equal(["Egress"], spec.PolicyTypes);
        Assert.Null(spec.Ingress);
        Assert.Equal(DeploymentId, spec.PodSelector.MatchLabels["vpole.cloud/resource-deployment-id"]);
        Assert.Equal(2, spec.Egress.Count);
        var peers = spec.Egress[0];
        Assert.Equal("5432", Assert.Single(peers.Ports).Port.Value);
        var peer = Assert.Single(peers.To);
        Assert.Null(peer.NamespaceSelector);
        Assert.Equal(DeploymentId, peer.PodSelector.MatchLabels["vpole.cloud/resource-deployment-id"]);
        Assert.Equal(TenantId, peer.PodSelector.MatchLabels["vpole.cloud/tenant-id"]);
        var kubernetesApi = spec.Egress[1];
        Assert.Equal("6443", Assert.Single(kubernetesApi.Ports).Port.Value);
        Assert.Equal(["192.0.2.10/32", "192.0.2.11/32"], kubernetesApi.To.Select(item => item.IpBlock.Cidr));
    }

    [Fact]
    public async Task Apply_WithoutRules_IgnoresConfiguredPlatformAddresses()
    {
        Assert.IsType<ResourceEgressPolicyApplied>((await ReconcileAsync(ResourceEgressRules.None)).Value);

        Assert.Empty(Policy().Spec.Egress ?? []);
    }

    [Fact]
    public async Task Apply_AddsAConfiguredClusterDnsAddressForEveryWorkload()
    {
        _destinations = Destinations(
            (DeploymentTargetNetworkDestinationsDto.ClusterDnsName,
                new DeploymentTargetCidrNetworkDestinationDto(["169.254.20.10/32"], [53])));

        await ReconcileAsync(ResourceEgressRules.None);

        var dns = Assert.Single(Policy().Spec.Egress);
        Assert.Equal(["UDP", "TCP"], dns.Ports.Select(port => port.Protocol));
        Assert.Equal("169.254.20.10/32", Assert.Single(dns.To).IpBlock.Cidr);
    }

    [Fact]
    public async Task Apply_PodDestination_SelectsNamespaceAndLabelsTogether()
    {
        _destinations = _destinations with
        {
            Entries = _destinations.Entries.Add(
                DeploymentTargetNetworkDestinationsDto.BackupStorageName,
                new DeploymentTargetPodNetworkDestinationDto(
                    "storage",
                    ImmutableDictionary<string, string>.Empty.Add("app", "s3"),
                    [8333])),
        };

        await ReconcileAsync(DatabaseRules);

        var peer = Assert.Single(
            Assert.Single(Policy().Spec.Egress, rule => rule.Ports.Any(port => port.Port.Value == "8333")).To);
        Assert.Equal("storage", peer.NamespaceSelector.MatchLabels["kubernetes.io/metadata.name"]);
        Assert.Equal("s3", peer.PodSelector.MatchLabels["app"]);
    }

    [Fact]
    public async Task RemovedRequiredDestination_ClosesItAndReportsItsName()
    {
        await ReconcileAsync(DatabaseRules);
        _destinations = DeploymentTargetNetworkDestinationsDto.None;
        _targetRevision = 2;

        var outcome = await ReconcileAsync(DatabaseRules);

        Assert.Equal(
            DeploymentTargetNetworkDestinationsDto.KubernetesApiName,
            Assert.IsType<ResourceEgressPolicyDestinationUnavailable>(outcome.Value).Destination);
        Assert.DoesNotContain(Policy().Spec.Egress, rule => rule.To.Any(peer => peer.IpBlock is not null));
    }

    [Fact]
    public async Task Delete_ClosesThePolicyEvenWhenTheDestinationIsMissing()
    {
        await ReconcileAsync(DatabaseRules);
        _destinations = DeploymentTargetNetworkDestinationsDto.None;
        _deployment = _deployment.RequestDeletion(new DateTime(2026, 9, 27, 10, 1, 0, DateTimeKind.Utc));

        Assert.IsType<ResourceEgressPolicyNotApplied>((await ReconcileAsync(DatabaseRules)).Value);
        Assert.NotEmpty(Policy().Spec.Egress);

        Assert.IsType<ResourceEgressPolicyApplied>((await ReconcileAsync(null)).Value);
        Assert.Empty(Policy().Spec.Egress ?? []);
    }

    [Fact]
    public async Task SeveralPeerPorts_AreWrittenInOrder()
    {
        // The ports of a replicated SeaweedFS instance, out of order.
        int[] ports = [9333, 19333, 8333, 18444, 8888, 18888, 8444, 5432];

        await ReconcileAsync(ResourceEgressRules.None with { PeerTcpPorts = [.. ports.Select(NetworkPort.Create)] });

        var rule = Assert.Single(Policy().Spec.Egress);
        Assert.Equal(ports.Order().Select(port => $"{port}"), rule.Ports.Select(port => port.Port.Value));
    }

    [Fact]
    public async Task InternetAccess_ExcludesPrivateRangesAndTheOperatorsAddresses()
    {
        _destinations = Destinations(
            (DeploymentTargetNetworkDestinationsDto.KubernetesApiName,
                new DeploymentTargetCidrNetworkDestinationDto(["10.1.2.3/32", "93.184.216.10/32"], [6443])),
            ("cluster-nodes", new DeploymentTargetCidrNetworkDestinationDto(["192.0.0.0/8", "2001:db8::/32"], [22])));

        await ReconcileAsync(ResourceEgressRules.None with { InternetAccess = true });

        var rule = Assert.Single(Policy().Spec.Egress);
        Assert.Null(rule.Ports);
        var block = Assert.Single(rule.To).IpBlock;
        Assert.Equal("0.0.0.0/0", block.Cidr);
        // 10.1.2.3/32 is already inside 10.0.0.0/8, and 2001:db8::/32 is not an IPv4 range.
        Assert.Equal(
            new[]
            {
                "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12",
                "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16", "198.18.0.0/15",
                "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/4", "240.0.0.0/4", "168.63.129.16/32",
                "93.184.216.10/32", "192.0.0.0/8",
            }.Order(StringComparer.Ordinal),
            block.Except.Order(StringComparer.Ordinal));

        await ReconcileAsync(ResourceEgressRules.None);
        Assert.Empty(Policy().Spec.Egress ?? []);
    }

    [Fact]
    public async Task ForeignPolicyWithReservedName_IsNeverReplaced()
    {
        _api.Seed(
            new V1NetworkPolicy
            {
                ApiVersion = "networking.k8s.io/v1",
                Kind = "NetworkPolicy",
                Metadata = new V1ObjectMeta { Name = PolicyName, NamespaceProperty = Namespace },
                Spec = new V1NetworkPolicySpec { PodSelector = new V1LabelSelector(), PolicyTypes = ["Ingress"] },
            });

        var outcome = await ReconcileAsync(DatabaseRules);

        Assert.True(Assert.IsType<ResourceEgressPolicyNotApplied>(outcome.Value).OwnershipConflict);
        Assert.Equal(["Ingress"], Policy().Spec.PolicyTypes);
    }

    [Fact]
    public async Task KubernetesFailure_IsRetryable()
    {
        _api.Fail(request => request.Path.EndsWith("/networkpolicies", StringComparison.Ordinal), HttpStatusCode.Forbidden);

        var outcome = await ReconcileAsync(DatabaseRules);

        Assert.False(Assert.IsType<ResourceEgressPolicyNotApplied>(outcome.Value).OwnershipConflict);
    }

    private V1NetworkPolicy Policy() => _api.Get<V1NetworkPolicy>(Namespace, PolicyName)!;

    private async Task<ReconcileResourceEgressPolicyOutcome> ReconcileAsync(ResourceEgressRules? rules)
    {
        using var kubernetes = _api.CreateClient();
        var subject = new KubernetesResourceEgressPolicyManager(
            new KubernetesResourcePolicyWriter(
                (_, _) => Task.FromResult<ResourceDeployment?>(_deployment),
                (_, _) => Task.FromResult<LookupDeploymentTargetOutcome>(Target()),
                (_, _) =>
                    Task.FromResult<EnsureRuntimeCellIngressBaselineOutcome>(new RuntimeCellIngressBaselineReady()),
                new FixedClientProvider(kubernetes)));
        return await subject.InvokeAsync(
            new ResourceEgressPolicyRequest(
                new ResourcePolicyIdentity(
                    TenantId,
                    ResourceType,
                    _deployment.ResourceId,
                    DeploymentId,
                    RuntimeCellId,
                    TargetId,
                    Namespace,
                    _deployment.DesiredGeneration,
                    TargetWorkloadConfigurationRevision: 1),
                rules));
    }

    private static DeploymentTargetNetworkDestinationsDto Destinations(
        params (string Name, DeploymentTargetNetworkDestinationDto Destination)[] entries) => new(
        entries.ToImmutableDictionary(entry => entry.Name, entry => entry.Destination));

    private DeploymentTargetLookupDto Target() => new(
        TargetId,
        "Target",
        "cluster",
        "InCluster",
        1,
        new DeploymentTargetWorkloadConfigurationLookupDto(
            _targetRevision,
            Ingress: null,
            new DeploymentTargetNetworkSourcesDto(ImmutableDictionary<string, DeploymentTargetNetworkSourceDto>.Empty),
            _destinations),
        1,
        Enabled: true,
        AcceptsWorkloads: true,
        DeletionRequested: false,
        HealthStatus: "Healthy",
        TechnicalName: "test-target",
        NetworkPolicy: new DeploymentTargetNetworkPolicyDto(
            NetworkPolicyEnforcementStatus.Supported,
            NetworkPolicyReadiness.EnforcementAttested,
            NetworkPolicyReason.OperatorAttestedSupported,
            DateTime.UnixEpoch,
            NetworkPolicyEvidenceSource.OperatorAttestation,
            false));

    private static ResourceDeployment Deployment()
    {
        var now = new DateTime(2026, 9, 27, 10, 0, 0, DateTimeKind.Utc);
        return ResourceDeploymentFactory.Create(
            TenantId,
            ResourceType,
            "507f1f77bcf86cd799439012",
            "507f1f77bcf86cd799439013",
            "507f1f77bcf86cd799439014",
            ResolvedResourcePlacement.Create(
                RuntimeCellId,
                TargetId,
                Namespace,
                runtimeCellGeneration: 1,
                targetWorkloadConfigurationRevision: 1,
                ingress: null,
                storage: null,
                ResourceDeploymentTestData.Compute(),
                now),
            ResourcePlacementCapability.SingleTarget,
            runtimeCellReady: true,
            ResourceDeploymentFactory.DefaultOptions with { Id = DeploymentId, CreatedAtUtc = now });
    }

    private sealed class FixedClientProvider(
        IKubernetes kubernetes
    ) : IKubernetesClientProvider
    {
        public Task<IKubernetes> GetAsync(string deploymentTargetId, CancellationToken cancellationToken = default) =>
            Task.FromResult(kubernetes);

        public Task<IKubernetes> GetForCleanupAsync(
            string deploymentTargetId,
            CancellationToken cancellationToken = default) => Task.FromResult(kubernetes);

        public Task<IKubernetes> GetDefaultAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("A persisted target is required.");
    }
}
