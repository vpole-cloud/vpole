// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using k8s;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.RedisServices.Application.Kubernetes;
using Pole.Features.RedisServices.Domain;
using Pole.Features.RedisServices.Tests.Kubernetes.Infrastructure;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Workloads;
using StackExchange.Redis;
using Xunit;

namespace Pole.Features.RedisServices.Tests.Kubernetes.RedisServices;

/// <summary>
///     Shows that a Redis with zero replicas keeps its data and address. Redis has no password in vPole, so there is none
///     to compare. How long a step takes is recorded and not asserted.
/// </summary>
[Trait("Layer", "Kubernetes")]
[Trait("Concern", "Feature")]
[Trait("Scope", "SingleCluster")]
[Trait("Feature", "RedisServices")]
public sealed class RedisStopKubernetesTests(
    KubernetesClusterFixture fixture
) : KubernetesIntegrationTestBase(fixture)
{
    [KubernetesFact]
    public async Task Redis_without_replicas_keeps_its_claim_and_returns_with_its_data()
    {
        var journal = new TestPhaseJournal(nameof(Redis_without_replicas_keeps_its_claim_and_returns_with_its_data));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        var ct = timeout.Token;
        var manifest = Manifest();
        await ApplyAsync(manifest, generation: 1, ct);
        await WaitUntilReadyAsync(manifest, ct);
        Step(journal, "created");
        await UseAsync(manifest, database => database.StringSetAsync("before", "kept"), ct);
        var claim = await ClaimAsync(manifest, ct);
        var service = await ServiceAsync(manifest, ct);

        await StopAsync(manifest, generation: 2, ct);
        Step(journal, "stopped");
        // An apply from before the deletion must not start Redis again.
        Assert.IsType<RedisKubernetesStoppedLater>(await TryApplyAsync(manifest, generation: 1, ct));
        Assert.Empty((await Kubernetes.CoreV1.ListNamespacedPodAsync(NamespaceName, cancellationToken: ct)).Items);
        Assert.Equal(claim.Metadata.Uid, (await ClaimAsync(manifest, ct)).Metadata.Uid);

        // The manifest always has one replica, so an ordinary apply restores Redis.
        await ApplyAsync(manifest, generation: 3, ct);
        await WaitUntilReadyAsync(manifest, ct);
        Step(journal, "started");
        Assert.Equal("kept", await UseAsync(manifest, database => database.StringGetAsync("before"), ct));
        await UseAsync(manifest, database => database.StringSetAsync("after", "written"), ct);
        Assert.Equal("written", await UseAsync(manifest, database => database.StringGetAsync("after"), ct));
        Assert.Equal(claim.Metadata.Uid, (await ClaimAsync(manifest, ct)).Metadata.Uid);
        // The service has no address of its own: applications find Redis by the name of the service.
        Assert.Equal(service.Metadata.Uid, (await ServiceAsync(manifest, ct)).Metadata.Uid);

        await StopAsync(manifest, generation: 4, ct);
        Assert.IsType<RedisKubernetesDeleted>(
            (await RedisKubernetesResourceManager.DeleteAsync(Kubernetes, Cleanup(manifest), ct)).Value);
        await TestWait.UntilAsync(
            async token =>
                (await Kubernetes.CoreV1.ListNamespacedPersistentVolumeClaimAsync(
                    NamespaceName,
                    cancellationToken: token)).Items.Count == 0 &&
                (await Kubernetes.CoreV1.ListPersistentVolumeAsync(cancellationToken: token)).Items.All(volume =>
                    volume.Metadata.Name != claim.Spec.VolumeName),
            TimeSpan.FromMinutes(3),
            "The volume of the deleted Redis did not go away.",
            ct,
            TimeSpan.FromSeconds(1));
        Step(journal, "erased");
    }

    /// <summary>CI publishes a step as a hash with the time since the start of the test.</summary>
    private static void Step(TestPhaseJournal journal, string name) => journal.Record(TestPhase.Action, name);

    private RedisInKubernetes Manifest()
    {
        const string name = "redis-stop";
        var redis = RedisFactory.Create(
            tenantId: RedisTestData.TenantId,
            name: name,
            resourceGroupId: "rg-k8s",
            spec: new RedisSpec(new Storage(1, RedisTestData.DefaultStorageProfileId)),
            options: RedisFactory.DefaultCreateOptions with { Id = name, Tags = ImmutableHashSet<string>.Empty });
        return redis.ToKubernetes(
            NamespaceName,
            new ResourceDeploymentStorageConfiguration(RedisTestData.DefaultStorageProfileId, Target.StorageClassName),
            new ResourceDeploymentComputeConfiguration(
                "507f1f77bcf86cd799439019",
                DeploymentTargetId: "507f1f77bcf86cd799439020",
                DisplayName: "General purpose",
                new ResourceDeploymentComputeResourceValues(100, 128),
                new ResourceDeploymentComputeResourceValues(1000, 256),
                ComputeArchitecture.Any,
                [],
                [],
                [],
                [],
                [],
                RuntimeClassName: null),
            new WorkloadIdentityLabels(
                redis.TenantId,
                redis.ResourceGroupId,
                "scope-44",
                "cell-44",
                "target-44",
                "Redis",
                redis.Id,
                "deployment-44"));
    }

    private async Task ApplyAsync(
        RedisInKubernetes manifest,
        long generation,
        CancellationToken ct) => Assert.IsType<RedisKubernetesApplied>(await TryApplyAsync(manifest, generation, ct));

    private async Task<object?> TryApplyAsync(
        RedisInKubernetes manifest,
        long generation,
        CancellationToken ct) => (await RedisKubernetesResourceManager.ApplyAsync(
        Kubernetes,
        manifest,
        RedisResourceDeploymentMetadata.Create(generation, DateTime.UtcNow),
        ct)).Value;

    private RedisKubernetesCleanup Cleanup(RedisInKubernetes manifest) => new(
        manifest.Redis.Name,
        NamespaceName,
        manifest.PlacementIdentity);

    private async Task StopAsync(
        RedisInKubernetes manifest,
        long generation,
        CancellationToken ct)
    {
        Assert.IsType<RedisKubernetesStopped>(
            (await RedisKubernetesResourceManager.StopAsync(
                Kubernetes,
                Cleanup(manifest),
                RedisResourceDeploymentMetadata.Create(generation, DateTime.UtcNow),
                ct)).Value);
        await TestWait.UntilAsync(
            async token =>
                (await Kubernetes.CoreV1.ListNamespacedPodAsync(NamespaceName, cancellationToken: token)).Items.Count ==
                0 &&
                // The controller writes the status after the pod is gone, and an apply at that moment gets a conflict.
                (await Kubernetes.AppsV1.ReadNamespacedStatefulSetAsync(
                    manifest.StatefulSetName,
                    NamespaceName,
                    cancellationToken: token)).Status is { Replicas: 0 },
            TimeSpan.FromMinutes(3),
            "Redis did not stop.",
            ct,
            TimeSpan.FromMilliseconds(500));
    }

    private Task WaitUntilReadyAsync(RedisInKubernetes manifest, CancellationToken ct) => TestWait.UntilAsync(
        async token =>
            (await Kubernetes.CoreV1.ListNamespacedPodAsync(NamespaceName, cancellationToken: token)).Items.Any(pod =>
                pod.Metadata.Name == $"{manifest.StatefulSetName}-0" && pod.Metadata.DeletionTimestamp is null &&
                pod.Status?.Conditions?.Any(condition => condition is { Type: "Ready", Status: "True" }) == true),
        TimeSpan.FromMinutes(5),
        "Redis did not become ready.",
        ct,
        TimeSpan.FromMilliseconds(500));

    private Task<V1PersistentVolumeClaim> ClaimAsync(RedisInKubernetes manifest, CancellationToken ct) =>
        Kubernetes.CoreV1.ReadNamespacedPersistentVolumeClaimAsync(
            manifest.VolumeClaimName,
            NamespaceName,
            cancellationToken: ct);

    private Task<V1Service> ServiceAsync(RedisInKubernetes manifest, CancellationToken ct) =>
        Kubernetes.CoreV1.ReadNamespacedServiceAsync(manifest.ServiceName, NamespaceName, cancellationToken: ct);

    private async Task<T> UseAsync<T>(
        RedisInKubernetes manifest,
        Func<IDatabase, Task<T>> action,
        CancellationToken ct)
    {
        await using var portForward = await KubernetesPortForwardSession.StartAsync(
            Target,
            NamespaceName,
            $"service/{manifest.ServiceName}",
            remotePort: 6379,
            ct);
        await using var connection = await ConnectionMultiplexer.ConnectAsync(
            $"127.0.0.1:{portForward.LocalPort},connectTimeout=15000,syncTimeout=15000,asyncTimeout=15000,abortConnect=false");
        return await action(connection.GetDatabase());
    }
}
