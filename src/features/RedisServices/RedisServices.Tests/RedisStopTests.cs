// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using k8s;
using k8s.Models;
using Microsoft.Extensions.Options;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Kubernetes;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Testing.Kubernetes;
using Pole.Workloads;
using Xunit;
using Redis = Pole.Features.RedisServices.Domain.Redis;

namespace Pole.Features.RedisServices.Tests;

/// <summary>
///     A deleted Redis stops and keeps its volume. Requests can arrive late or overlap, because an apply can outlive its
///     lease; the number is always the generation of the request.
/// </summary>
[Trait("Layer", "Fast")]
[Trait("Feature", "RedisServices")]
public sealed class RedisStopTests : IDisposable
{
    private const string Namespace = "workloads";
    private const string Name = "redis-cache";
    private const string PodName = "redis-cache-0";
    private const string TargetId = "507f1f77bcf86cd799439016";
    private const string Generation = "vpole.cloud/deployment-generation";

    private static readonly DateTime NowUtc = new(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);

    private static readonly Redis Active = RedisFactory.Create(
        tenantId: "507f1f77bcf86cd799439011",
        name: "cache",
        resourceGroupId: "507f1f77bcf86cd799439013",
        spec: new RedisSpec(new Storage(1, "507f1f77bcf86cd799439018")),
        options: RedisFactory.DefaultCreateOptions with { Id = "507f1f77bcf86cd799439012" });

    private static readonly Redis Deleted = Active.BeginDeletion(NowUtc, TimeSpan.FromDays(7));

    private static readonly Redis Purging = Deleted.BeginPurge(NowUtc.AddDays(7));

    private readonly FakeKubernetesApi api = new FakeKubernetesApi().AddNamespace(Namespace);
    private readonly IKubernetes client;
    private bool targetKnown = true;

    public RedisStopTests() => client = api.CreateClient();

    public void Dispose() => client.Dispose();

    [Fact]
    public async Task Stop_ends_the_pod_and_keeps_everything_else()
    {
        await ApplyAsync(1, Active);
        var running = StatefulSet()!;
        // The stop needs nothing from the settings of the cluster, so it does not wait for them.
        targetKnown = false;

        var stopped = Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(await ApplyAsync(2, Deleted));

        Assert.Empty(stopped.Endpoints);
        AssertState(replicas: 0, generation: 2);
        var kept = StatefulSet()!;
        Assert.Equal(running.Metadata.Uid, kept.Metadata.Uid);
        Assert.Equal(running.Metadata.Labels, kept.Metadata.Labels);
        Assert.Equal(KubernetesJson.Serialize(running.Spec.Template), KubernetesJson.Serialize(kept.Spec.Template));
        Assert.Equal("Retain", kept.Spec.PersistentVolumeClaimRetentionPolicy.WhenScaled);
        Assert.NotNull(api.Get<V1Service>(Namespace, "redis-cache-svc"));
        Assert.DoesNotContain(api.Requests, request => request.Verb == "delete");
    }

    [Fact]
    public async Task Repeated_stop_writes_nothing()
    {
        await ApplyAsync(1, Active);
        await ApplyAsync(2, Deleted);
        var version = StatefulSet()!.Metadata.ResourceVersion;

        Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(await ApplyAsync(2, Deleted));

        Assert.Equal(version, StatefulSet()!.Metadata.ResourceVersion);
    }

    [Fact]
    public async Task Stop_without_a_StatefulSet_creates_nothing()
    {
        Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(await ApplyAsync(2, Deleted));

        Assert.Null(StatefulSet());
        Assert.Empty(api.List<V1Service>());
    }

    [Fact]
    public async Task Stop_does_not_touch_a_pod_that_an_outdated_wait_holds()
    {
        await ApplyAsync(1, Active);
        SeedHeldPod();
        var before = api.Requests.Count;

        await ApplyAsync(2, Deleted);

        AssertState(replicas: 0, generation: 2);
        Assert.NotNull(api.Get<V1Pod>(Namespace, PodName));
        Assert.DoesNotContain(api.Requests.Skip(before), request => request.Resource == "pods");
    }

    [Fact]
    public async Task Restore_starts_the_same_StatefulSet()
    {
        await ApplyAsync(1, Active);
        var uid = StatefulSet()!.Metadata.Uid;
        await ApplyAsync(2, Deleted);

        var restored = Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(await ApplyAsync(3, Active));

        Assert.Single(restored.Endpoints);
        AssertState(replicas: 1, generation: 3);
        Assert.Equal(uid, StatefulSet()!.Metadata.Uid);
    }

    [Fact]
    public async Task Late_apply_does_not_start_a_stopped_Redis()
    {
        await ApplyAsync(1, Active);
        await ApplyAsync(3, Deleted);

        // It read Redis before the deletion, so it still believes that Redis is active.
        var late = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(await ApplyAsync(2, Active));

        Assert.Equal("RedisStoppedLater", late.FailureCode);
        AssertState(replicas: 0, generation: 3);
    }

    [Fact]
    public async Task Apply_that_creates_after_the_stop_stops_Redis_again()
    {
        await ApplyAsync(2, Deleted);
        Assert.Null(StatefulSet());

        await ApplyAsync(1, Active, Deleted);

        Assert.Equal(0, StatefulSet()!.Spec.Replicas);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Apply_that_creates_after_the_removal_removes_what_it_wrote(bool documentIsGone)
    {
        await ApplyAsync(1, Active, documentIsGone ? null : Purging);

        Assert.Null(StatefulSet());
        Assert.Empty(api.List<V1Service>());
    }

    [Fact]
    public async Task Failed_apply_that_wrote_the_StatefulSet_stops_a_deleted_Redis_too()
    {
        api.Fail(request => request.Is("create", "services"), HttpStatusCode.InternalServerError);

        await ApplyAsync(1, Active, Deleted);

        Assert.Equal(0, StatefulSet()!.Spec.Replicas);
    }

    [Fact]
    public async Task Late_stop_does_not_end_a_restored_Redis()
    {
        await ApplyAsync(1, Active);
        await ApplyAsync(2, Deleted);
        await ApplyAsync(3, Active);

        var late = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(await ApplyAsync(2, Deleted));

        Assert.Equal("RedisStartedLater", late.FailureCode);
        AssertState(replicas: 1, generation: 3);
    }

    /// <summary>The late stop has read the stopped state before the restore, and writes after it.</summary>
    [Fact]
    public async Task Stop_that_a_restore_overtakes_does_not_end_the_restored_Redis()
    {
        await ApplyAsync(1, Active);
        var gate = api.Gate(request => request.Is("patch", "statefulsets", Name));
        var late = ApplyAsync(2, Deleted);
        await gate.Reached;
        await ApplyAsync(3, Active);
        gate.Release();

        Assert.Equal(
            "KubernetesStopFailed",
            Assert.IsType<ResourceDeploymentAdapterResult.Failed>(await late).FailureCode);
        AssertState(replicas: 1, generation: 3);
    }

    [Fact]
    public async Task Stop_after_the_erasure_started_changes_nothing()
    {
        await ApplyAsync(1, Active);

        var late = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(await ApplyAsync(2, Purging));

        Assert.Equal("RedisNotActive", late.FailureCode);
        AssertState(replicas: 1, generation: 1);
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Stop_that_the_cluster_refuses_is_tried_again(HttpStatusCode status)
    {
        await ApplyAsync(1, Active);
        api.Fail(request => request.Is("patch", "statefulsets", Name), status);

        var refused = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(await ApplyAsync(2, Deleted));

        Assert.Equal("KubernetesStopFailed", refused.FailureCode);
        Assert.True(refused.Retryable);
        AssertState(replicas: 1, generation: 1);
    }

    [Fact]
    public async Task Stop_leaves_the_StatefulSet_of_another_deployment_alone()
    {
        await ApplyAsync(1, Active);
        api.Modify<V1StatefulSet>(
            Namespace,
            Name,
            statefulSet => statefulSet.Metadata.Labels["vpole.cloud/resource-deployment-id"] = "another");

        var refused = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(await ApplyAsync(2, Deleted));

        Assert.Equal("KubernetesOwnershipConflict", refused.FailureCode);
        AssertState(replicas: 1, generation: 1);
    }

    /// <param name="read">What the apply reads, one after the other. The last one stays.</param>
    private Task<ResourceDeploymentAdapterResult> ApplyAsync(long generation, params Redis?[] read)
    {
        var reads = new Queue<Redis?>(read);
        return new RedisResourceDeploymentAdapter(
            (
                _, _,
                _) => Task.FromResult(reads.Count > 1 ? reads.Dequeue() : reads.Peek()),
            new FixedKubernetesClientProvider(client),
            (id, _) => Task.FromResult<LookupDeploymentTargetOutcome>(
                targetKnown ? Target(id) : new DeploymentTargetLookupError(new DeploymentTargetNotFound(id))),
            Options.Create(new NetworkPolicyWaitOptions())).ApplyAsync(Context(generation));
    }

    private V1StatefulSet? StatefulSet() => api.Get<V1StatefulSet>(Namespace, Name);

    private void AssertState(int replicas, long generation)
    {
        var statefulSet = StatefulSet()!;
        Assert.Equal(replicas, statefulSet.Spec.Replicas);
        Assert.Equal(generation.ToString(), statefulSet.Metadata.Annotations[Generation]);
    }

    private void SeedHeldPod()
    {
        var statefulSet = StatefulSet()!;
        api.Seed(
            new V1Pod
            {
                Metadata = new V1ObjectMeta
                {
                    Name = PodName,
                    NamespaceProperty = Namespace,
                    Labels = statefulSet.Spec.Template.Metadata.Labels,
                    OwnerReferences =
                    [
                        new V1OwnerReference
                        {
                            ApiVersion = "apps/v1",
                            Kind = "StatefulSet",
                            Name = Name,
                            Uid = statefulSet.Metadata.Uid,
                        },
                    ],
                },
                Spec = statefulSet.Spec.Template.Spec,
                Status = new V1PodStatus
                {
                    InitContainerStatuses =
                    [
                        new V1ContainerStatus
                        {
                            Name = NetworkPolicyWait.WorkloadContainer,
                            Image = "outdated",
                            ImageID = "",
                            State = new V1ContainerState { Running = new V1ContainerStateRunning() },
                        },
                    ],
                },
            });
    }

    private static DeploymentTargetLookupDto Target(string id) => new(
        id,
        "Target",
        "cluster",
        "Kubeconfig",
        ConnectionVersion: 1,
        new DeploymentTargetWorkloadConfigurationLookupDto(
            Revision: 1,
            Ingress: null,
            new DeploymentTargetNetworkSourcesDto(ImmutableDictionary<string, DeploymentTargetNetworkSourceDto>.Empty),
            DeploymentTargetNetworkDestinationsDto.None),
        Revision: 1,
        Enabled: true,
        AcceptsWorkloads: true,
        DeletionRequested: false,
        "Healthy",
        TechnicalName: "target",
        DeploymentTargetNetworkPolicyDto.Unknown with
        {
            Readiness = NetworkPolicyReadiness.EnforcementAttested,
            EnforcedFromPodStart = true,
        });

    private static ResourceDeploymentReconciliationContext Context(long generation) => new(
        new ResourceDeploymentReconciliationSnapshot(
            "507f1f77bcf86cd799439017",
            Active.TenantId,
            RedisResourceDeployment.ResourceType,
            Active.Id,
            Active.ResourceGroupId,
            "507f1f77bcf86cd799439014",
            "507f1f77bcf86cd799439015",
            ResourceRevision: generation,
            FixedReplicas: 1,
            DesiredGeneration: generation,
            UpdatedAtUtc: NowUtc,
            new ResourceDeploymentResolvedPlacementSnapshot(
                TargetId,
                TargetWorkloadConfigurationRevision: 1,
                Namespace,
                Ingress: null,
                new ResourceDeploymentStorageConfiguration("507f1f77bcf86cd799439018", "fast"),
                new ResourceDeploymentComputeConfiguration(
                    "507f1f77bcf86cd799439019",
                    TargetId,
                    "General purpose",
                    new ResourceDeploymentComputeResourceValues(250, 256),
                    new ResourceDeploymentComputeResourceValues(1000, 1024),
                    ComputeArchitecture.Any,
                    [],
                    [],
                    [],
                    [],
                    [],
                    RuntimeClassName: null))));
}
