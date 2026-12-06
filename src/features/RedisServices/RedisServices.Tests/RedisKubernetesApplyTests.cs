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

    [Fact]
    public async Task Apply_creates_the_instance_and_reapply_updates_compute_in_place()
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace);
        using var client = api.CreateClient();
        Assert.IsType<RedisKubernetesApplied>((await ApplyAsync(client, Compute(250, 128, 1000, 256))).Value);
        var created = api.Get<V1StatefulSet>(Namespace, Name)!;
        var serviceName = RedisInKubernetes.BuildServiceName(Name);
        var createdService = api.Get<V1Service>(Namespace, serviceName)!;

        var outcome = await ApplyAsync(client, Compute(1000, 256, 2000, 512, revision: 2));

        Assert.IsType<RedisKubernetesApplied>(outcome.Value);
        Assert.Equal("redis:8-alpine", Assert.Single(created.Spec.Template.Spec.Containers).Image);
        Assert.Equal("None", createdService.Spec.ClusterIP);
        Assert.Equal("redis", Assert.Single(createdService.Spec.Ports).Name);
        var updated = api.Get<V1StatefulSet>(Namespace, Name)!;
        var container = Assert.Single(updated.Spec.Template.Spec.Containers);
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

    private static Task<RedisKubernetesApplyOutcome> ApplyAsync(
        k8s.IKubernetes client,
        ResourceDeploymentComputeConfiguration compute) => RedisKubernetesResourceManager.ApplyAsync(
        client,
        Redis.ToKubernetes(
            Namespace,
            new ResourceDeploymentStorageConfiguration("507f1f77bcf86cd799439018", 1, "standard"),
            compute,
            new WorkloadIdentityLabels(
                Redis.TenantId,
                Redis.ResourceGroupId,
                "scope",
                "cell",
                "target",
                RedisResourceDeployment.KubernetesResourceTypeLabel,
                Redis.Id,
                "deployment")),
        RedisResourceDeploymentMetadata.Create("deployment", "cell", "target", 1, DateTime.UnixEpoch));

    private static ResourceDeploymentComputeConfiguration Compute(
        int requestCpu,
        int requestMemory,
        int limitCpu,
        int limitMemory,
        int revision = 1) => new(
        "507f1f77bcf86cd799439019",
        revision,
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
