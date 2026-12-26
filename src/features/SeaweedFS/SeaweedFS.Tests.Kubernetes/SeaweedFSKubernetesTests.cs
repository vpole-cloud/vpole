// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Diagnostics;
using k8s;
using k8s.Models;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Kubernetes;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Telemetry.Contracts;
using Pole.Testing;
using Pole.Workloads;
using Xunit;

namespace Pole.Features.SeaweedFS.Tests.Kubernetes;

[Trait("Layer", "Kubernetes")]
[Trait("Concern", "Feature")]
[Trait("Scope", "SingleCluster")]
[Trait("Feature", "SeaweedFS")]
public sealed class SeaweedFSKubernetesTests(
    KubernetesClusterFixture fixture
) : KubernetesIntegrationTestBase(fixture)
{
    private const string ComputePoolLabel = "vpole.cloud/compute-pool";

    /// <summary>
    ///     The placement leaves exactly one node for each of the three gateways, so a rollout that first starts a fourth
    ///     pod cannot finish.
    /// </summary>
    [KubernetesFact("topology", "cnpg", "seaweedfs")]
    public async Task Replicated_instance_serves_metrics_and_replaces_its_gateways_on_three_nodes()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        var ct = timeout.Token;
        var pools = await Kubernetes.CoreV1.ListNodeAsync(labelSelector: ComputePoolLabel, cancellationToken: ct);
        Assert.Equal(3, pools.Items.Count);
        var (instance, deployment) = Subject();
        var adapter = Adapter(instance);
        var name = SeaweedFSNames.Instance(instance.Id);
        var gatewayName = SeaweedFSNames.S3Service(instance.Id);

        await ApplyUntilSucceededAsync(adapter, deployment, ct);
        await WaitForGatewayRolloutAsync(gatewayName, ct);
        await AssertMetricsAsync(deployment, ct);
        await AssertDeclaredSourcesAsync(deployment, ct);

        // Back to the strategy that the operator leaves to Kubernetes: one gateway more than there are nodes.
        await Kubernetes.AppsV1.PatchNamespacedDeploymentAsync(
            new V1Patch("{\"spec\":{\"strategy\":null}}", V1Patch.PatchType.MergePatch),
            gatewayName,
            NamespaceName,
            cancellationToken: ct);
        await Kubernetes.CustomObjects.PatchNamespacedCustomObjectAsync(
            new V1Patch(
                new { spec = new { s3 = new { limits = new { memory = "640Mi" } } } },
                V1Patch.PatchType.MergePatch),
            SeaweedFSObjectKind.Cluster.Group,
            "v1",
            NamespaceName,
            SeaweedFSObjectKind.Cluster.Plural,
            name,
            cancellationToken: ct);
        await WaitUntilAsync(
            async () => (await GatewayPodsAsync(deployment, ct)).Any(IsUnschedulable),
            "The operator's rollout did not get stuck on an unschedulable gateway.",
            TimeSpan.FromMinutes(3),
            ct);
        var stuck = await Kubernetes.AppsV1.ReadNamespacedDeploymentAsync(
            gatewayName,
            NamespaceName,
            cancellationToken: ct);
        Assert.Equal(3, stuck.Status.AvailableReplicas);

        await SeaweedFSGatewayRollout.ReplaceInPlaceAsync(
            Kubernetes,
            SeaweedFSDeploymentAdapter.Options(instance, deployment),
            ct);
        await WaitForGatewayRolloutAsync(gatewayName, ct);

        // The adapter restores the memory limit, so the operator writes the Deployment again and replaces every pod.
        var before = (await GatewayPodsAsync(deployment, ct)).Select(pod => pod.Metadata.Uid).ToHashSet();
        await ApplyUntilSucceededAsync(adapter, deployment, ct);
        await WaitUntilAsync(
            async () => (await GatewayPodsAsync(deployment, ct)).All(pod => !before.Contains(pod.Metadata.Uid)),
            "The operator did not replace the gateways.",
            TimeSpan.FromMinutes(5),
            ct);
        var gateway = await WaitForGatewayRolloutAsync(gatewayName, ct);
        Assert.Equal("0", gateway.Spec.Strategy.RollingUpdate.MaxSurge.Value);
        Assert.Equal("1", gateway.Spec.Strategy.RollingUpdate.MaxUnavailable.Value);
    }

    private async Task AssertMetricsAsync(ResourceDeploymentReconciliationSnapshot deployment, CancellationToken ct)
    {
        foreach (var endpoint in SeaweedFSMetrics.Endpoints)
        {
            var pods = await PodsAsync(deployment, endpoint.Component, ct);
            Assert.Equal(3, pods.Count);
            foreach (var pod in pods)
                Assert.Contains(
                    "\nSeaweedFS_build_info{",
                    await ReadPodMetricsAsync(pod.Metadata.Name, endpoint.Port, ct),
                    StringComparison.Ordinal);
        }
    }

    /// <summary>
    ///     The operator names the containers and ports. The pods of the metadata cluster carry the same identity labels,
    ///     and nothing of them is declared.
    /// </summary>
    private async Task AssertDeclaredSourcesAsync(
        ResourceDeploymentReconciliationSnapshot deployment,
        CancellationToken ct)
    {
        var sources = SeaweedFSTelemetry.Resource.Sources;
        var pods = await InstancePodsAsync();
        foreach (var endpoint in Assert.IsType<FixedMetricsEndpoints>(sources.Metrics).Endpoints)
        {
            var containers = pods.SelectMany(pod => pod.Spec.Containers)
                .Where(container => container.Name == endpoint.Container)
                .ToArray();
            Assert.Equal(3, containers.Length);
            Assert.All(
                containers,
                container => Assert.Equal(
                    endpoint.Port,
                    Assert.Single(container.Ports, port => port.Name == endpoint.PortName).ContainerPort));
        }

        var declared = Assert.IsType<NamedContainerLogs>(sources.Logs).Containers;
        V1Pod[] metadata = [];
        // The instance is ready with two of the three metadata pods; the last one can still join.
        await WaitUntilAsync(
            async () =>
            {
                metadata = (await InstancePodsAsync()).Where(pod => pod.Metadata.Labels.ContainsKey("cnpg.io/cluster"))
                    .ToArray();
                return metadata.Count(pod => pod.Spec.Containers.Any(container => container.Name == "postgres")) == 3;
            },
            "The metadata cluster did not get its three pods.",
            TimeSpan.FromMinutes(5),
            ct);
        Assert.DoesNotContain(
            metadata.SelectMany(pod => pod.Spec.Containers),
            container => declared.Contains(container.Name));

        async Task<IList<V1Pod>> InstancePodsAsync() => (await Kubernetes.CoreV1.ListNamespacedPodAsync(
            NamespaceName,
            labelSelector: $"vpole.cloud/resource-deployment-id={deployment.Id}",
            cancellationToken: ct)).Items;
    }

    private async Task ApplyUntilSucceededAsync(
        SeaweedFSDeploymentAdapter adapter,
        ResourceDeploymentReconciliationSnapshot deployment,
        CancellationToken ct)
    {
        ResourceDeploymentAdapterResult? last = null;
        await WaitUntilAsync(
            async () =>
            {
                last = await adapter.ApplyAsync(new ResourceDeploymentReconciliationContext(deployment), ct);
                Assert.True(last is not ResourceDeploymentAdapterResult.Failed { Retryable: false }, last.ToString());
                return last is ResourceDeploymentAdapterResult.Succeeded;
            },
            "The instance did not become ready.",
            TimeSpan.FromMinutes(10),
            ct);
    }

    private async Task<V1Deployment> WaitForGatewayRolloutAsync(string name, CancellationToken ct)
    {
        V1Deployment? gateway = null;
        await WaitUntilAsync(
            async () =>
            {
                gateway = await Kubernetes.AppsV1.ReadNamespacedDeploymentAsync(
                    name,
                    NamespaceName,
                    cancellationToken: ct);
                return gateway.Status is { Replicas: 3, UpdatedReplicas: 3, AvailableReplicas: 3 } status &&
                    status.ObservedGeneration == gateway.Metadata.Generation;
            },
            "The gateway rollout did not finish.",
            TimeSpan.FromMinutes(5),
            ct);
        return gateway!;
    }

    private Task<IList<V1Pod>> GatewayPodsAsync(
        ResourceDeploymentReconciliationSnapshot deployment,
        CancellationToken ct) => PodsAsync(deployment, SeaweedFSMetrics.S3.Component, ct);

    private async Task<IList<V1Pod>> PodsAsync(
        ResourceDeploymentReconciliationSnapshot deployment,
        string component,
        CancellationToken ct) => (await Kubernetes.CoreV1.ListNamespacedPodAsync(
        NamespaceName,
        labelSelector: $"vpole.cloud/resource-deployment-id={deployment.Id},app.kubernetes.io/component={component}",
        cancellationToken: ct)).Items;

    private static bool IsUnschedulable(V1Pod pod) => pod.Status?.Conditions?.Any(condition =>
        condition is { Type: "PodScheduled", Status: "False", Reason: "Unschedulable" }) == true;

    private async Task WaitUntilAsync(
        Func<Task<bool>> condition,
        string message,
        TimeSpan limit,
        CancellationToken ct)
    {
        var elapsed = Stopwatch.StartNew();
        while (!await condition())
        {
            if (elapsed.Elapsed > limit)
                throw await CreateTimeoutExceptionAsync(message);
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }

    private (SeaweedFSService Instance, ResourceDeploymentReconciliationSnapshot Deployment) Subject()
    {
        var instance = SeaweedFSFactory.Create(
            Id(),
            "media",
            Id(),
            new(SeaweedFSMode.Replicated, new(1, Id()), new DedicatedPostgresSeaweedFSMetadata()),
            ImmutableHashSet<string>.Empty,
            Id(),
            new(1, 1, 1, 1));
        var deployment = new ResourceDeploymentReconciliationSnapshot(
            Id(),
            instance.TenantId,
            SeaweedFSResourceDeployment.ResourceType,
            instance.Id,
            instance.ResourceGroupId,
            Id(),
            Id(),
            1,
            1,
            1,
            DateTime.UtcNow,
            new ResourceDeploymentResolvedPlacementSnapshot(
                Id(),
                1,
                NamespaceName,
                null,
                new ResourceDeploymentStorageConfiguration(
                    instance.Spec.Storage.StorageProfileId,
                    Target.StorageClassName),
                new ResourceDeploymentComputeConfiguration(
                    Id(),
                    "target",
                    "Three nodes",
                    new ResourceDeploymentComputeResourceValues(50, 128),
                    new ResourceDeploymentComputeResourceValues(1000, 512),
                    ComputeArchitecture.Any,
                    [],
                    [],
                    [
                        new ResourceDeploymentNodeAffinityTerm(
                        [
                            new ResourceDeploymentNodeAffinityExpression(
                                ComputePoolLabel,
                                ComputeNodeAffinityOperator.Exists,
                                [])
                        ])
                    ],
                    [],
                    [
                        new ResourceDeploymentToleration(
                            "vpole.cloud/dedicated",
                            ComputeTolerationOperator.Equal,
                            "isolated",
                            ComputeTaintEffect.NoSchedule,
                            null)
                    ],
                    null)));
        return (instance, deployment);
    }

    private SeaweedFSDeploymentAdapter Adapter(SeaweedFSService instance) => new(
        (
            _, _,
            _) => Task.FromResult<SeaweedFSService?>(instance),
        (
            _, _,
            _) => Task.FromResult<IReadOnlyList<SeaweedFSBucket>>([]),
        (
                _, _,
                _) =>
            Task.FromResult<ReadManagedSecretOutcome>(
                new ManagedSecretValues(
                    Id(),
                    "admin",
                    ManagedSecretKubernetesType.Opaque,
                    1,
                    ImmutableDictionary<string, string>.Empty
                        .Add("accessKey", "admin-access")
                        .Add("secretKey", Guid.NewGuid().ToString("N")))),
        (_, _) => throw new InvalidOperationException("The metadata cluster is dedicated."),
        new LabClientProvider(Kubernetes),
        new SeaweedFSBucketReconciler(
            (_, _) => throw new InvalidOperationException("The instance has no buckets."),
            (_, _) => throw new InvalidOperationException("The instance has no buckets."),
            new SeaweedFSBucketOperations(
                null!,
                (
                    _, _,
                    _, _) => Task.FromResult<SeaweedFSBucket?>(null))),
        new SeaweedFSIngress((_, _) =>
            Task.FromResult<ReconcileResourceIngressPolicyOutcome>(new ResourceIngressPolicyApplied())),
        Options.Create(new SeaweedFSSettings()),
        TimeProvider.System);

    private static string Id() => ObjectId.GenerateNewId().ToString();

    private sealed class LabClientProvider(
        IKubernetes client
    ) : IKubernetesClientProvider
    {
        public Task<IKubernetes> GetAsync(string deploymentTargetId, CancellationToken cancellationToken = default) =>
            Task.FromResult(client);

        public Task<IKubernetes> GetForCleanupAsync(
            string deploymentTargetId,
            CancellationToken cancellationToken = default) => Task.FromResult(client);

        public Task<IKubernetes> GetDefaultAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(client);
    }
}
