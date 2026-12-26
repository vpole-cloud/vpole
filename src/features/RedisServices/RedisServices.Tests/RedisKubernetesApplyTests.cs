// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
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

    private static Task<RedisKubernetesApplyOutcome> ApplyAsync(
        IKubernetes client,
        ResourceDeploymentComputeConfiguration compute,
        long generation = 1) => RedisKubernetesResourceManager.ApplyAsync(
        client,
        Redis.ToKubernetes(
            Namespace,
            new ResourceDeploymentStorageConfiguration("507f1f77bcf86cd799439018", "standard"),
            compute,
            Identity),
        RedisResourceDeploymentMetadata.Create(generation, DateTime.UnixEpoch.AddDays(generation)));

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
