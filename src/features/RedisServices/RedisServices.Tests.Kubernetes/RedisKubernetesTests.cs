// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Diagnostics;
using System.Net;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Kubernetes;
using Pole.Features.RedisServices.Domain;
using Pole.Features.RedisServices.Tests.Kubernetes.Infrastructure;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Workloads;
using StackExchange.Redis;
using Xunit;
using RedisEntity = Pole.Features.RedisServices.Domain.Redis;

namespace Pole.Features.RedisServices.Tests.Kubernetes.RedisServices;

[Trait("Layer", "Kubernetes")]
[Trait("Concern", "Feature")]
[Trait("Scope", "SingleCluster")]
[Trait("Feature", "RedisServices")]
public sealed class RedisKubernetesTests(
    KubernetesClusterFixture fixture
) : KubernetesIntegrationTestBase(fixture)
{
    [KubernetesFact]
    public async Task Apply_creates_an_instance_that_becomes_ready_and_answers_ping()
    {
        // Reapply, compute updates and deletion are covered against the fake in RedisKubernetesApplyTests.
        var (redis, storage, compute) = BuildTestRedis("redis-k8s");
        var redisInKubernetes = redis.ToKubernetes(
            NamespaceName,
            storage,
            compute,
            new WorkloadIdentityLabels(
                redis.TenantId,
                redis.ResourceGroupId,
                "scope-44",
                "cell-44",
                "target-44",
                "Redis",
                redis.Id,
                "deployment-44"));

        var outcome = await RedisKubernetesResourceManager.ApplyAsync(
            Kubernetes,
            redisInKubernetes,
            RedisResourceDeploymentMetadata.Create(1, DateTime.UtcNow));
        Assert.IsType<RedisKubernetesApplied>(outcome.Value);
        await WaitForStatefulSetReadyAsync(redisInKubernetes.StatefulSetName);

        await using var portForward = await KubernetesPortForwardSession.StartAsync(
            Target,
            NamespaceName,
            $"service/{redisInKubernetes.ServiceName}",
            remotePort: 6379);
        await using var connection = await ConnectionMultiplexer.ConnectAsync(
            $"127.0.0.1:{portForward.LocalPort},connectTimeout=15000,syncTimeout=15000,abortConnect=false");
        var pong = await connection.GetDatabase().PingAsync();

        Assert.True(pong > TimeSpan.Zero);
        var podName = $"{redisInKubernetes.StatefulSetName}-0";

        for (var scrape = 0; scrape < 20; scrape++)
            Assert.Contains(
                "\nredis_up 1\n",
                await ReadPodMetricsAsync(podName, RedisMetricsExporter.Port),
                StringComparison.Ordinal);

        // A restarted exporter would make the pod unready and take Redis out of its Service.
        var pod = await Kubernetes.CoreV1.ReadNamespacedPodAsync(podName, NamespaceName);
        Assert.Equal(
            [("metrics", true, 0), ("redis", true, 0)],
            pod.Status.ContainerStatuses.Select(status => (status.Name, status.Ready, status.RestartCount)).Order());
    }

    [KubernetesFact]
    public async Task Pod_survives_a_release_without_changes_and_is_replaced_by_other_compute()
    {
        var (redis, storage, compute) = BuildTestRedis("redis-restarts");
        var manifest = redis.ToKubernetes(
            NamespaceName,
            storage,
            compute,
            new WorkloadIdentityLabels(
                redis.TenantId,
                redis.ResourceGroupId,
                "scope-44",
                "cell-44",
                "target-44",
                "Redis",
                redis.Id,
                "deployment-44"));

        var original = await ApplyAndWaitForPodAsync(manifest, generation: 1);
        var repeated = await ApplyAndWaitForPodAsync(manifest, generation: 2);
        var resized = await ApplyAndWaitForPodAsync(
            manifest with
            {
                ComputeConfiguration = compute with { Limits = new ResourceDeploymentComputeResourceValues(500, 256) },
            },
            generation: 3);

        Assert.Equal(original, repeated);
        Assert.NotEqual(original, resized);
    }

    [KubernetesFact]
    public async Task Data_survives_the_restarts_that_add_and_remove_the_wait_for_the_network_policy()
    {
        await AllowOnlyDnsAsync();
        var manifest = BuildManifest("redis-wait-data");
        var pods = new List<string> { await ApplyAndWaitForPodAsync(manifest, generation: 1) };
        // Redis would write this key to its volume by itself only after an hour.
        await UseDatabaseAsync(manifest, database => database.StringSetAsync("kept", "value"));

        // The upgrade adds the wait, the administrator confirms the cluster, and then withdraws that.
        string?[] images = [NetworkPolicyWait.DefaultImage, null, NetworkPolicyWait.DefaultImage];
        foreach (var image in images)
        {
            pods.Add(
                await ApplyAndWaitForPodAsync(
                    manifest with { NetworkPolicyWaitImage = image },
                    generation: pods.Count + 1));

            var pod = await Kubernetes.CoreV1.ReadNamespacedPodAsync(manifest.PodName, NamespaceName);
            Assert.Equal(image is null ? 0 : 1, pod.Spec.InitContainers?.Count ?? 0);
            Assert.Equal("value", await UseDatabaseAsync(manifest, database => database.StringGetAsync("kept")));
        }

        Assert.Equal(pods.Count, pods.Distinct().Count());
    }

    [KubernetesFact]
    public async Task Pod_that_waits_for_ever_is_replaced_after_the_wait_is_turned_off()
    {
        // Without a policy the API server stays open, so the wait never ends.
        var manifest = BuildManifest("redis-wait-stuck");
        Assert.IsType<RedisKubernetesApplied>(
            (await RedisKubernetesResourceManager.ApplyAsync(
                Kubernetes,
                manifest with { NetworkPolicyWaitImage = NetworkPolicyWait.DefaultImage },
                RedisResourceDeploymentMetadata.Create(1, DateTime.UtcNow))).Value);
        var held = await WaitForHeldPodAsync(manifest);

        var replaced = await ApplyAndWaitForPodAsync(manifest, generation: 2);

        Assert.NotEqual(held, replaced);
    }

    [KubernetesFact]
    public async Task Deletion_releases_the_claim_after_a_graceful_Pod_shutdown_longer_than_thirty_seconds()
    {
        var (redis, storage, compute) = BuildTestRedis("redis-graceful-delete");
        var manifest = redis.ToKubernetes(
            NamespaceName,
            storage,
            compute,
            new WorkloadIdentityLabels(
                redis.TenantId,
                redis.ResourceGroupId,
                "scope-44",
                "cell-44",
                "target-44",
                "Redis",
                redis.Id,
                "deployment-44"));
        var statefulSet = manifest.ToStatefulSet();
        statefulSet.Spec.Template.Spec.TerminationGracePeriodSeconds = 45;
        statefulSet.Spec.Template.Spec.Containers.Single(container => container.Name == "redis").Lifecycle
            = new V1Lifecycle
            {
                PreStop = new V1LifecycleHandler
                {
                    Exec = new V1ExecAction { Command = ["sh", "-c", "sleep 35"] },
                },
            };
        await Kubernetes.AppsV1.CreateNamespacedStatefulSetAsync(statefulSet, NamespaceName);
        await Kubernetes.CoreV1.CreateNamespacedServiceAsync(manifest.ToService(), NamespaceName);
        await WaitForStatefulSetReadyAsync(manifest.StatefulSetName);

        Assert.IsType<RedisKubernetesDeleted>(
            (await RedisKubernetesResourceManager.DeleteAsync(
                Kubernetes,
                new RedisKubernetesCleanup(redis.Name, NamespaceName, manifest.PlacementIdentity))).Value);
        var podName = $"{manifest.StatefulSetName}-0";

        await AssertResourceDeletedAsync(
            $"PersistentVolumeClaim/{manifest.VolumeClaimName}",
            () => Kubernetes.CoreV1.ReadNamespacedPersistentVolumeClaimAsync(manifest.VolumeClaimName, NamespaceName));
        await AssertResourceDeletedAsync(
            $"Pod/{podName}",
            () => Kubernetes.CoreV1.ReadNamespacedPodAsync(podName, NamespaceName));
    }

    private RedisInKubernetes BuildManifest(string name)
    {
        var (redis, storage, compute) = BuildTestRedis(name);
        return redis.ToKubernetes(
            NamespaceName,
            storage,
            compute,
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

    /// <summary>The egress that Redis has in a cell of vPole.</summary>
    private Task AllowOnlyDnsAsync() => Kubernetes.NetworkingV1.CreateNamespacedNetworkPolicyAsync(
        new V1NetworkPolicy
        {
            Metadata = new V1ObjectMeta { Name = "only-dns" },
            Spec = new V1NetworkPolicySpec
            {
                PodSelector = new V1LabelSelector(),
                PolicyTypes = ["Egress"],
                Egress =
                [
                    new V1NetworkPolicyEgressRule
                    {
                        Ports =
                        [
                            new V1NetworkPolicyPort { Protocol = "UDP", Port = 53 },
                            new V1NetworkPolicyPort { Protocol = "TCP", Port = 53 },
                        ],
                    },
                ],
            },
        },
        NamespaceName);

    private async Task<T> UseDatabaseAsync<T>(RedisInKubernetes manifest, Func<IDatabase, Task<T>> use)
    {
        await using var portForward = await KubernetesPortForwardSession.StartAsync(
            Target,
            NamespaceName,
            $"service/{manifest.ServiceName}",
            remotePort: 6379);
        await using var connection = await ConnectionMultiplexer.ConnectAsync(
            $"127.0.0.1:{portForward.LocalPort},connectTimeout=15000,syncTimeout=15000,abortConnect=false");
        return await use(connection.GetDatabase());
    }

    /// <summary>Waits until the wait has checked the API server at least once and returns the UID of the pod.</summary>
    private async Task<string> WaitForHeldPodAsync(RedisInKubernetes manifest)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(180))
        {
            var pods = await Kubernetes.CoreV1.ListNamespacedPodAsync(
                NamespaceName,
                fieldSelector: $"metadata.name={manifest.PodName}");
            if (pods.Items.SingleOrDefault() is { } pod &&
                pod.Status.InitContainerStatuses?.Single().State?.Running is not null)
            {
                await using var log = await Kubernetes.CoreV1.ReadNamespacedPodLogAsync(
                    manifest.PodName,
                    NamespaceName,
                    NetworkPolicyWait.WorkloadContainer);
                using var reader = new StreamReader(log);
                if ((await reader.ReadToEndAsync()).Contains("API server is still reachable", StringComparison.Ordinal))
                {
                    Assert.True(NetworkPolicyWait.Holds(pod));
                    return pod.Metadata.Uid;
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        throw await CreateTimeoutExceptionAsync("The wait for the network policy did not hold the pod.");
    }

    /// <summary>Waits until Pole reports the generation as ready and returns the UID of its current pod.</summary>
    private async Task<string> ApplyAndWaitForPodAsync(RedisInKubernetes manifest, long generation)
    {
        Assert.IsType<RedisKubernetesApplied>(
            (await RedisKubernetesResourceManager.ApplyAsync(
                Kubernetes,
                manifest,
                RedisResourceDeploymentMetadata.Create(generation, DateTime.UtcNow))).Value);
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(180))
        {
            var observed = Assert.IsType<ObservedWorkload>(
                await KubernetesWorkloadObservation.StatefulSetAsync(
                    Kubernetes,
                    manifest.StatefulSetName,
                    NamespaceName,
                    manifest.PlacementIdentity,
                    generation,
                    CancellationToken.None));
            if (observed.Ready)
            {
                var current = Assert.Single(observed.Pods, pod => pod.CurrentGeneration);
                return (await Kubernetes.CoreV1.ReadNamespacedPodAsync(current.Name, NamespaceName)).Metadata.Uid;
            }

            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        throw await CreateTimeoutExceptionAsync($"Generation {generation} was not reported as ready.");
    }

    private ( RedisEntity Redis, ResourceDeploymentStorageConfiguration Storage, ResourceDeploymentComputeConfiguration
        Compute) BuildTestRedis(string name)
    {
        var spec = new RedisSpec(new Storage(1, RedisTestData.DefaultStorageProfileId));

        var redis = RedisFactory.Create(
            tenantId: RedisTestData.TenantId,
            name: name,
            resourceGroupId: "rg-k8s",
            spec: spec,
            options: RedisFactory.DefaultCreateOptions with
            {
                Id = name,
                Tags = ImmutableHashSet.Create("cache"),
            });
        var storage = new ResourceDeploymentStorageConfiguration(
            RedisTestData.DefaultStorageProfileId,
            Target.StorageClassName);
        var compute = new ResourceDeploymentComputeConfiguration(
            "507f1f77bcf86cd799439019",
            DeploymentTargetId: "507f1f77bcf86cd799439020",
            DisplayName: "General purpose",
            new ResourceDeploymentComputeResourceValues(250, 128),
            new ResourceDeploymentComputeResourceValues(1000, 256),
            ComputeArchitecture.Any,
            [],
            [],
            [],
            [],
            [],
            RuntimeClassName: null);
        return (redis, storage, compute);
    }

    private async Task WaitForStatefulSetReadyAsync(string statefulSetName, int timeoutSeconds = 180)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);

        while (DateTime.UtcNow < deadline)
        {
            var statefulSet = await Kubernetes.AppsV1.ReadNamespacedStatefulSetAsync(statefulSetName, NamespaceName);
            var readyReplicas = statefulSet.Status?.ReadyReplicas ?? 0;
            if (readyReplicas >= 1)
                return;

            await Task.Delay(TimeSpan.FromSeconds(2));
        }

        throw await CreateTimeoutExceptionAsync(
            $"StatefulSet '{statefulSetName}' did not become ready in namespace '{NamespaceName}'.");
    }

    private async Task AssertResourceDeletedAsync<T>(
        string resource,
        Func<Task<T>> readCall,
        int timeoutSeconds = 90)
    {
        // Pod shutdown may consume the default 30-second grace period before PVC protection and GC complete.
        var elapsed = Stopwatch.StartNew();

        while (elapsed.Elapsed < TimeSpan.FromSeconds(timeoutSeconds))
        {
            try
            {
                await readCall();
            }
            catch (HttpOperationException ex) when (ex.Response?.StatusCode == HttpStatusCode.NotFound)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        throw await CreateTimeoutExceptionAsync($"{resource} was not deleted within {timeoutSeconds} seconds.");
    }
}
