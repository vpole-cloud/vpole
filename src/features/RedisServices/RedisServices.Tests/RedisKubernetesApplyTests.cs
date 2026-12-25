// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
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
    private const string Name = "redis-cache";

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
        var created = api.Get<V1StatefulSet>(Namespace, Name)!;
        var serviceName = RedisInKubernetes.BuildServiceName(Name);
        var createdService = api.Get<V1Service>(Namespace, serviceName)!;

        var outcome = await ApplyAsync(client, Compute(1000, 256, 2000, 512));

        Assert.IsType<RedisKubernetesApplied>(outcome.Value);
        Assert.Equal("redis:8-alpine", RedisContainer(created).Image);
        Assert.Equal("None", createdService.Spec.ClusterIP);
        Assert.Equal("redis", Assert.Single(createdService.Spec.Ports).Name);
        var updated = api.Get<V1StatefulSet>(Namespace, Name)!;
        var container = RedisContainer(updated);
        Assert.Equal(created.Metadata.Uid, updated.Metadata.Uid);
        Assert.Equal("1", container.Resources.Requests["cpu"].ToString());
        Assert.Equal("256Mi", container.Resources.Requests["memory"].ToString());
        Assert.Equal("2", container.Resources.Limits["cpu"].ToString());
        Assert.Equal("512Mi", container.Resources.Limits["memory"].ToString());
        var service = api.Get<V1Service>(Namespace, serviceName)!;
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

        await RedisKubernetesResourceManager.DeleteAsync(client, Name, Namespace);
        await RedisKubernetesResourceManager.DeleteAsync(client, Name, Namespace);

        Assert.Null(api.Get<V1StatefulSet>(Namespace, Name));
        Assert.Null(api.Get<V1Service>(Namespace, RedisInKubernetes.BuildServiceName(Name)));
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

    private static V1Container RedisContainer(V1StatefulSet statefulSet) =>
        Assert.Single(statefulSet.Spec.Template.Spec.Containers, container => container.Name == "redis");

    /// <summary>Checks that the generation is reported as ready and returns the UID of its pod.</summary>
    private static async Task<string> CurrentPodAsync(
        FakeKubernetesApi api,
        k8s.IKubernetes client,
        long generation)
    {
        var observed = Assert.IsType<ObservedWorkload>(
            await KubernetesWorkloadObservation.StatefulSetAsync(
                client,
                Name,
                Namespace,
                Identity,
                generation,
                CancellationToken.None));
        Assert.True(observed.Ready);
        Assert.True(Assert.Single(observed.Pods).CurrentGeneration);
        return Assert.Single(api.List<V1Pod>(Namespace)).Metadata.Uid;
    }

    private static Task<RedisKubernetesApplyOutcome> ApplyAsync(
        k8s.IKubernetes client,
        ResourceDeploymentComputeConfiguration compute,
        long generation = 1) => RedisKubernetesResourceManager.ApplyAsync(
        client,
        Redis.ToKubernetes(
            Namespace,
            new ResourceDeploymentStorageConfiguration("507f1f77bcf86cd799439018", "standard"),
            compute,
            Identity),
        RedisResourceDeploymentMetadata.Create(
            "deployment",
            "cell",
            "target",
            generation,
            DateTime.UnixEpoch.AddDays(generation)));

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
