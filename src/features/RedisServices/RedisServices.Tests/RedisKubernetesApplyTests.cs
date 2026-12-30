// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using k8s;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Kubernetes;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Testing.Kubernetes;
using Pole.Workloads;
using Xunit;
using Redis = Pole.Features.RedisServices.Domain.Redis;

namespace Pole.Features.RedisServices.Tests;

/// <summary>The Redis StatefulSet and Service lifecycle against a stateful API.</summary>
[Trait("Layer", "Fast")]
[Trait("Feature", "RedisServices")]
public sealed class RedisKubernetesApplyTests
{
    private const string Namespace = "workloads";
    private const string Name = "cache";
    private const string StatefulSetName = "redis-cache";
    private const string ServiceName = "redis-cache-svc";
    private const string PodName = "redis-cache-0";
    private const string ClaimName = "redis-data-redis-cache-0";

    private static readonly Redis Redis = RedisFactory.Create(
        tenantId: "507f1f77bcf86cd799439011",
        name: Name,
        resourceGroupId: "507f1f77bcf86cd799439013",
        spec: new RedisSpec(new Storage(1, "507f1f77bcf86cd799439018")),
        options: RedisFactory.DefaultCreateOptions with
        {
            Id = "507f1f77bcf86cd799439012",
            Tags = ImmutableHashSet.Create("cache"),
        });

    private static readonly WorkloadIdentityLabels Identity = new(
        Redis.TenantId,
        Redis.ResourceGroupId,
        "scope",
        "cell",
        "target",
        RedisResourceDeployment.KubernetesResourceTypeLabel,
        Redis.Id,
        "deployment");

    [Fact]
    public async Task Apply_creates_the_instance_and_reapply_updates_compute_in_place()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);
        using var client = api.CreateClient();
        Assert.IsType<RedisKubernetesApplied>((await ApplyAsync(client, Compute(250, 128, 1000, 256))).Value);
        var created = api.Get<V1StatefulSet>(Namespace, StatefulSetName)!;
        var createdService = api.Get<V1Service>(Namespace, ServiceName)!;

        var outcome = await ApplyAsync(client, Compute(1000, 256, 2000, 512));

        Assert.IsType<RedisKubernetesApplied>(outcome.Value);
        Assert.Equal("redis:8-alpine", RedisContainer(created).Image);
        Assert.Equal("None", createdService.Spec.ClusterIP);
        Assert.Equal("redis", Assert.Single(createdService.Spec.Ports).Name);
        var updated = api.Get<V1StatefulSet>(Namespace, StatefulSetName)!;
        var container = RedisContainer(updated);
        Assert.Equal(created.Metadata.Uid, updated.Metadata.Uid);
        Assert.Equal("1", container.Resources.Requests["cpu"].ToString());
        Assert.Equal("256Mi", container.Resources.Requests["memory"].ToString());
        Assert.Equal("2", container.Resources.Limits["cpu"].ToString());
        Assert.Equal("512Mi", container.Resources.Limits["memory"].ToString());
        var service = api.Get<V1Service>(Namespace, ServiceName)!;
        Assert.Equal(createdService.Metadata.Uid, service.Metadata.Uid);
        Assert.Equal("None", service.Spec.ClusterIP);
    }

    [Fact]
    public async Task Pod_survives_a_release_without_changes_and_is_replaced_by_other_compute()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace).SimulateControllers();
        using var client = api.CreateClient();
        await ApplyAsync(client, Compute(250, 128, 1000, 256), generation: 1);
        var original = await CurrentPodAsync(api, client, generation: 1);

        await ApplyAsync(client, Compute(250, 128, 1000, 256), generation: 2);
        var repeated = await CurrentPodAsync(api, client, generation: 2);
        await ApplyAsync(client, Compute(1000, 256, 2000, 512), generation: 3);
        var resized = await CurrentPodAsync(api, client, generation: 3);

        Assert.Equal(original, repeated);
        Assert.NotEqual(original, resized);
    }

    // A StatefulSet does not replace a pod that never became ready.
    [Theory]
    [InlineData(null)]
    [InlineData("registry.example.test/busybox")]
    public async Task Pod_held_by_an_outdated_wait_is_replaced(string? wantedImage)
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);
        using var client = api.CreateClient();
        var held = await ApplyAndHoldPodAsync(api, client);

        Assert.IsType<RedisKubernetesApplied>((await ApplyWaitAsync(client, wantedImage)).Value);

        Assert.Null(api.Get<V1Pod>(Namespace, PodName));
        var options = Assert.Single(api.Requests, request => request.Is("delete", "pods", PodName)).Json!;
        Assert.Equal(held.Metadata.Uid, options["preconditions"]!["uid"]!.GetValue<string>());
        Assert.Equal(held.Metadata.ResourceVersion, options["preconditions"]!["resourceVersion"]!.GetValue<string>());
        // A Redis that has started since the check needs its grace period to write a snapshot.
        Assert.Null(options["gracePeriodSeconds"]);
    }

    [Fact]
    public async Task Pod_held_again_after_a_restart_of_its_node_is_replaced()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);
        using var client = api.CreateClient();
        await ApplyAndHoldPodAsync(
            api,
            client,
            pod =>
            {
                var redis = pod.Status.ContainerStatuses.Single(status => status.Name == "redis");
                redis.RestartCount = 1;
                redis.LastState = new V1ContainerState
                    { Terminated = new V1ContainerStateTerminated { ExitCode = 255 } };
            });

        Assert.IsType<RedisKubernetesApplied>((await ApplyWaitAsync(client, image: null)).Value);

        Assert.Null(api.Get<V1Pod>(Namespace, PodName));
    }

    public static TheoryData<string, Action<V1Pod>> PodsThatStay =>
        new()
        {
            {
                "Redis runs", pod =>
                {
                    Wait(pod).State = Ended(exitCode: 0);
                    pod.Status.ContainerStatuses.Single(status => status.Name == "redis").State = Running();
                }
            },
            {
                "Redis runs although the wait looks unfinished",
                pod => pod.Status.ContainerStatuses.Single(status => status.Name == "redis").State = Running()
            },
            { "The wait has ended", pod => Wait(pod).State = Ended(exitCode: 0) },
            {
                "Already being deleted", pod =>
                {
                    pod.Metadata.DeletionTimestamp = DateTime.UtcNow;
                    pod.Metadata.Finalizers = ["pole.test/keep"];
                }
            },
            { "Another StatefulSet owns it", pod => pod.Metadata.OwnerReferences.Single().Uid = "another" },
            { "It has no owner", pod => pod.Metadata.OwnerReferences = null },
            { "Another deployment", pod => pod.Metadata.Labels[PoleMetadataKeys.ResourceDeploymentId] = "another" },
        };

    [Theory]
    [MemberData(nameof(PodsThatStay))]
    public async Task Pod_stays_when_an_outdated_wait_does_not_hold_it_or_it_is_not_ours(
        string reason,
        Action<V1Pod> change)
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);
        using var client = api.CreateClient();
        var pod = await ApplyAndHoldPodAsync(api, client, change);

        Assert.IsType<RedisKubernetesApplied>((await ApplyWaitAsync(client, image: null)).Value);

        Assert.False(api.Requests.Any(request => request.Is("delete", "pods", PodName)), reason);
        AssertUnchanged(api, pod);
    }

    [Fact]
    public async Task Pod_stays_while_its_wait_is_the_wanted_one()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);
        using var client = api.CreateClient();
        var pod = await ApplyAndHoldPodAsync(api, client);

        Assert.IsType<RedisKubernetesApplied>((await ApplyWaitAsync(client, NetworkPolicyWait.DefaultImage)).Value);

        AssertUnchanged(api, pod);
    }

    [Fact]
    public async Task Pod_that_changes_after_the_check_stays()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);
        using var client = api.CreateClient();
        await ApplyAndHoldPodAsync(api, client);
        var gate = api.Gate(request => request.Is("delete", "pods", PodName));

        var apply = ApplyWaitAsync(client, image: null);
        await gate.Reached.WaitAsync(TimeSpan.FromSeconds(10));
        var changed = api.Modify<V1Pod>(Namespace, PodName, pod => Wait(pod).State = Ended(exitCode: 0))!;
        gate.Release();

        Assert.IsType<RedisKubernetesApplied>((await apply).Value);
        AssertUnchanged(api, changed);
    }

    [Fact]
    public async Task Missing_right_to_delete_a_held_pod_is_reported()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);
        using var client = api.CreateClient();
        var pod = await ApplyAndHoldPodAsync(api, client);
        api.Fail(request => request.Is("delete", "pods", PodName), HttpStatusCode.Forbidden);

        Assert.IsType<RedisKubernetesPodDeletionForbidden>((await ApplyWaitAsync(client, image: null)).Value);

        AssertUnchanged(api, pod);
    }

    [Fact]
    public async Task Missing_rights_to_pods_do_not_stop_an_instance_that_nothing_holds()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace).SimulateControllers();
        using var client = api.CreateClient();
        api.Fail(request => request.Resource == "pods", HttpStatusCode.Forbidden, times: int.MaxValue);

        // The first apply creates the pod, and the second one changes its wait.
        foreach (var image in new[] { NetworkPolicyWait.DefaultImage, null })
            Assert.IsType<RedisKubernetesApplied>((await ApplyWaitAsync(client, image)).Value);

        Assert.Null(api.Get<V1StatefulSet>(Namespace, StatefulSetName)!.Spec.Template.Spec.InitContainers);
    }

    [Fact]
    public async Task Delete_removes_the_instance_and_tolerates_missing_resources()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);
        using var client = api.CreateClient();
        Assert.IsType<RedisKubernetesApplied>((await ApplyAsync(client, Compute(250, 128, 1000, 256))).Value);

        Assert.IsType<RedisKubernetesDeleted>((await DeleteAsync(client)).Value);
        Assert.IsType<RedisKubernetesDeleted>((await DeleteAsync(client)).Value);

        Assert.Null(api.Get<V1StatefulSet>(Namespace, StatefulSetName));
        Assert.Null(api.Get<V1Service>(Namespace, ServiceName));
    }

    [Fact]
    public async Task Unreachable_target_becomes_a_typed_failure_naming_the_stage()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);
        using var client = api.CreateClient();
        api.Disconnect(request => request.Resource == "services");

        var outcome = await ApplyAsync(client, Compute(250, 128, 1000, 256));

        var failure = Assert.IsType<RedisKubernetesApplyFailed>(outcome.Value);
        Assert.Contains("applying the Service", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(PoleMetadataKeys.ResourceType)]
    [InlineData(PoleMetadataKeys.ResourceId)]
    [InlineData(PoleMetadataKeys.ResourceDeploymentId)]
    public async Task Apply_leaves_a_StatefulSet_of_another_owner_unchanged(string label)
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);
        using var client = api.CreateClient();
        await ApplyAsync(client, Compute(250, 128, 1000, 256));
        var foreign = Disown<V1StatefulSet>(api, StatefulSetName, label);

        var outcome = await ApplyAsync(client, Compute(1000, 256, 2000, 512), generation: 2);

        Assert.IsType<RedisKubernetesOwnershipConflict>(outcome.Value);
        AssertUnchanged(api, foreign);
    }

    [Fact]
    public async Task Apply_leaves_a_Service_of_another_owner_unchanged()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);
        using var client = api.CreateClient();
        await ApplyAsync(client, Compute(250, 128, 1000, 256));
        var foreign = Disown<V1Service>(api, ServiceName);

        var outcome = await ApplyAsync(client, Compute(250, 128, 1000, 256), generation: 2);

        Assert.IsType<RedisKubernetesOwnershipConflict>(outcome.Value);
        AssertUnchanged(api, foreign);
    }

    [Fact]
    public async Task New_instance_waits_until_the_volume_claim_of_a_deleted_one_is_gone()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);
        using var client = api.CreateClient();
        var claim = api.Seed(
            new V1PersistentVolumeClaim
            {
                Metadata = new V1ObjectMeta
                {
                    Name = ClaimName,
                    NamespaceProperty = Namespace,
                    Labels = (Identity with { ResourceId = "deleted", ResourceDeploymentId = "deleted" })
                        .ToDictionary(),
                },
            });

        var blocked = await ApplyAsync(client, Compute(250, 128, 1000, 256));

        Assert.IsType<RedisKubernetesOwnershipConflict>(blocked.Value);
        Assert.Null(api.Get<V1StatefulSet>(Namespace, StatefulSetName));
        AssertUnchanged(api, claim);

        api.Delete<V1PersistentVolumeClaim>(Namespace, ClaimName);

        Assert.IsType<RedisKubernetesApplied>((await ApplyAsync(client, Compute(250, 128, 1000, 256))).Value);
    }

    [Fact]
    public async Task Instance_finds_its_own_volume_claim_under_the_name_that_Kubernetes_gives_it()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace).SimulateControllers();
        using var client = api.CreateClient();
        await ApplyAsync(client, Compute(250, 128, 1000, 256));

        Assert.Equal(ClaimName, Assert.Single(api.List<V1PersistentVolumeClaim>(Namespace)).Metadata.Name);
        Assert.IsType<RedisKubernetesApplied>(
            (await ApplyAsync(client, Compute(250, 128, 1000, 256), generation: 2)).Value);
    }

    [Fact]
    public async Task Delete_removes_its_own_Service_and_leaves_a_StatefulSet_of_another_owner()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);
        using var client = api.CreateClient();
        await ApplyAsync(client, Compute(250, 128, 1000, 256));
        var foreign = Disown<V1StatefulSet>(api, StatefulSetName);

        var outcome = await DeleteAsync(client);

        Assert.IsType<RedisKubernetesOwnershipConflict>(outcome.Value);
        AssertUnchanged(api, foreign);
        Assert.Null(api.Get<V1Service>(Namespace, ServiceName));
    }

    [Fact]
    public async Task Delete_removes_its_own_StatefulSet_and_leaves_a_Service_of_another_owner()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);
        using var client = api.CreateClient();
        await ApplyAsync(client, Compute(250, 128, 1000, 256));
        var foreign = Disown<V1Service>(api, ServiceName);

        var outcome = await DeleteAsync(client);

        Assert.IsType<RedisKubernetesOwnershipConflict>(outcome.Value);
        AssertUnchanged(api, foreign);
        Assert.Null(api.Get<V1StatefulSet>(Namespace, StatefulSetName));
    }

    [Fact]
    public async Task Delete_checks_an_object_again_that_changed_after_the_check()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);
        using var client = api.CreateClient();
        await ApplyAsync(client, Compute(250, 128, 1000, 256));
        var gate = api.Gate(request => request.Is("delete", "statefulsets", StatefulSetName));

        var deletion = DeleteAsync(client);
        await gate.Reached.WaitAsync(TimeSpan.FromSeconds(10));
        api.Modify<V1StatefulSet>(
            Namespace,
            StatefulSetName,
            item => item.Metadata.Annotations["changed"] = "by a controller");
        gate.Release();

        Assert.IsType<RedisKubernetesDeleted>((await deletion).Value);
        Assert.Null(api.Get<V1StatefulSet>(Namespace, StatefulSetName));
    }

    [Fact]
    public async Task Delete_keeps_an_object_that_another_owner_created_after_the_check()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);
        using var client = api.CreateClient();
        await ApplyAsync(client, Compute(250, 128, 1000, 256));
        var gate = api.Gate(request => request.Is("delete", "services", ServiceName));

        var deletion = DeleteAsync(client);
        await gate.Reached.WaitAsync(TimeSpan.FromSeconds(10));
        api.Delete<V1Service>(Namespace, ServiceName);
        var foreign = api.Seed(
            new V1Service
            {
                Metadata = new V1ObjectMeta { Name = ServiceName, NamespaceProperty = Namespace },
                Spec = new V1ServiceSpec { Ports = [new V1ServicePort { Port = 80 }] },
            });
        gate.Release();

        Assert.IsType<RedisKubernetesOwnershipConflict>((await deletion).Value);
        AssertUnchanged(api, foreign);
    }

    /// <summary>Applies Redis with the default wait and adds its pod, which that wait holds.</summary>
    private static async Task<V1Pod> ApplyAndHoldPodAsync(
        FakeKubernetesApi api,
        IKubernetes client,
        Action<V1Pod>? change = null)
    {
        Assert.IsType<RedisKubernetesApplied>((await ApplyWaitAsync(client, NetworkPolicyWait.DefaultImage)).Value);
        var statefulSet = api.Get<V1StatefulSet>(Namespace, StatefulSetName)!;
        var template = statefulSet.Spec.Template;
        var pod = new V1Pod
        {
            Metadata = new V1ObjectMeta
            {
                Name = PodName,
                NamespaceProperty = Namespace,
                Labels = template.Metadata.Labels,
                OwnerReferences =
                [
                    new V1OwnerReference
                    {
                        ApiVersion = "apps/v1",
                        Kind = "StatefulSet",
                        Name = StatefulSetName,
                        Uid = statefulSet.Metadata.Uid,
                        Controller = true,
                    },
                ],
            },
            Spec = template.Spec,
            Status = new V1PodStatus
            {
                Phase = "Pending",
                InitContainerStatuses = [Status(NetworkPolicyWait.WorkloadContainer, Running())],
                ContainerStatuses =
                [
                    .. template.Spec.Containers.Select(container => Status(
                        container.Name,
                        new V1ContainerState { Waiting = new V1ContainerStateWaiting { Reason = "PodInitializing" } })),
                ],
            },
        };
        change?.Invoke(pod);
        return api.Seed(pod);
    }

    private static V1ContainerStatus Status(string name, V1ContainerState state) => new()
    {
        Name = name,
        Image = "image",
        ImageID = "",
        State = state,
    };

    private static V1ContainerStatus Wait(V1Pod pod) => pod.Status.InitContainerStatuses.Single();

    private static V1ContainerState Running() => new()
        { Running = new V1ContainerStateRunning { StartedAt = DateTime.UnixEpoch } };

    private static V1ContainerState Ended(int exitCode) => new()
        { Terminated = new V1ContainerStateTerminated { ExitCode = exitCode } };

    private static T Disown<T>(
        FakeKubernetesApi api,
        string name,
        string label = PoleMetadataKeys.ResourceId)
        where T : class, IKubernetesObject<V1ObjectMeta> => api.Modify<T>(
        Namespace,
        name,
        item => item.Metadata.Labels[label] = "foreign")!;

    private static void AssertUnchanged<T>(FakeKubernetesApi api, T foreign)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        var current = api.Get<T>(Namespace, foreign.Metadata.Name)!;
        Assert.Equal(foreign.Metadata.Uid, current.Metadata.Uid);
        Assert.Equal(foreign.Metadata.ResourceVersion, current.Metadata.ResourceVersion);
    }

    private static Task<RedisKubernetesDeleteOutcome> DeleteAsync(IKubernetes client) =>
        RedisKubernetesResourceManager.DeleteAsync(client, new RedisKubernetesCleanup(Name, Namespace, Identity));

    private static V1Container RedisContainer(V1StatefulSet statefulSet) => Assert.Single(
        statefulSet.Spec.Template.Spec.Containers,
        container => container.Name == "redis");

    /// <summary>Checks that the generation is reported as ready and returns the UID of its pod.</summary>
    private static async Task<string> CurrentPodAsync(
        FakeKubernetesApi api,
        IKubernetes client,
        long generation)
    {
        var observed = Assert.IsType<ObservedWorkload>(
            await KubernetesWorkloadObservation.StatefulSetAsync(
                client,
                StatefulSetName,
                Namespace,
                Identity,
                generation,
                CancellationToken.None));
        Assert.True(observed.Ready);
        Assert.True(Assert.Single(observed.Pods).CurrentGeneration);
        return Assert.Single(api.List<V1Pod>(Namespace)).Metadata.Uid;
    }

    private static Task<RedisKubernetesApplyOutcome> ApplyWaitAsync(IKubernetes client, string? image) =>
        RedisKubernetesResourceManager.ApplyAsync(
            client,
            Manifest(Compute(250, 128, 1000, 256)) with { NetworkPolicyWaitImage = image },
            RedisResourceDeploymentMetadata.Create(1, DateTime.UnixEpoch.AddDays(1)));

    private static Task<RedisKubernetesApplyOutcome> ApplyAsync(
        IKubernetes client,
        ResourceDeploymentComputeConfiguration compute,
        long generation = 1) => RedisKubernetesResourceManager.ApplyAsync(
        client,
        Manifest(compute),
        RedisResourceDeploymentMetadata.Create(generation, DateTime.UnixEpoch.AddDays(generation)));

    private static RedisInKubernetes Manifest(ResourceDeploymentComputeConfiguration compute) => Redis.ToKubernetes(
        Namespace,
        new ResourceDeploymentStorageConfiguration("507f1f77bcf86cd799439018", "standard"),
        compute,
        Identity);

    private static ResourceDeploymentComputeConfiguration Compute(
        int requestCpu,
        int requestMemory,
        int limitCpu,
        int limitMemory) => new(
        "507f1f77bcf86cd799439019",
        "target",
        "General purpose",
        new ResourceDeploymentComputeResourceValues(requestCpu, requestMemory),
        new ResourceDeploymentComputeResourceValues(limitCpu, limitMemory),
        ComputeArchitecture.Any,
        [],
        [],
        [],
        [],
        [],
        RuntimeClassName: null);
}
