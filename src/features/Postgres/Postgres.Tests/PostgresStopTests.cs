// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using k8s;
using k8s.Autorest;
using Microsoft.FSharp.Core;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.Postgres.Application;
using Pole.Features.Postgres.Application.Common;
using Pole.Features.Postgres.Application.Kubernetes;
using Pole.Features.Postgres.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.Secrets.Contracts;
using Pole.Testing.Kubernetes;
using Pole.Workloads;
using Xunit;

namespace Pole.Features.Postgres.Tests;

/// <summary>A deleted cluster is hibernated and keeps its volumes. Only a restore of vPole starts it again.</summary>
public sealed partial class PostgresStopTests : IDisposable
{
    private const string Namespace = "pole-data";
    private const string DeploymentId = "507f1f77bcf86cd799439017";
    private const string TargetId = "507f1f77bcf86cd799439016";
    private const string Hibernation = "cnpg.io/hibernation";
    private const string StoppedGeneration = "lifecycle.vpole.cloud/stopped-generation";
    private const string HibernatedBefore = "lifecycle.vpole.cloud/hibernated-before-stop";
    private const string AppliedGeneration = "vpole.cloud/deployment-generation";

    private static readonly DateTime NowUtc = new(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);

    private static readonly PostgresCluster Active = PostgresCluster.Create(
        "507f1f77bcf86cd799439011",
        "orders",
        "507f1f77bcf86cd799439013",
        17,
        "507f1f77bcf86cd799439018",
        new CreatePostgresClusterOptions(
            FSharpOption<string>.Some("507f1f77bcf86cd799439012"),
            1,
            10,
            PostgresReplicationMode.Asynchronous));

    private static readonly PostgresCluster Deleted = Active.BeginDeletion(NowUtc, TimeSpan.FromDays(7));

    private static readonly PostgresCluster Purging = Deleted.BeginPurge(NowUtc.AddDays(7));

    private static readonly string Name = PostgresClusterKubernetesBuilder.buildResourceName(Active.Id);

    private readonly FakeKubernetesApi api = new FakeKubernetesApi().AddNamespace(Namespace)
        .RegisterCustomResource("postgresql.cnpg.io", "v1", "clusters", "Cluster");

    private readonly IKubernetes client;
    private readonly List<string> ingress = [];

    public PostgresStopTests() => client = api.CreateClient();

    public void Dispose() => client.Dispose();

    [Fact]
    public async Task Stop_hibernates_the_cluster_and_changes_nothing_else()
    {
        await ApplyAsync(1, Active);
        var running = (await ClusterAsync())!;
        ingress.Clear();

        var stopped = Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(await ApplyAsync(2, Deleted));

        Assert.Empty(stopped.Endpoints);
        await AssertStoppedAsync(2);
        var kept = (await ClusterAsync())!;
        Assert.Equal(running["metadata"]!["uid"]!.ToString(), kept["metadata"]!["uid"]!.ToString());
        Assert.True(JsonNode.DeepEquals(running["spec"], kept["spec"]));
        Assert.True(JsonNode.DeepEquals(running["metadata"]!["labels"], kept["metadata"]!["labels"]));
        // The operator stops the instances through these rules, so the stop leaves them open.
        Assert.Empty(ingress);
        Assert.DoesNotContain(api.Requests, request => request.Verb == "delete");
    }

    [Fact]
    public async Task Repeated_stop_writes_nothing()
    {
        await ApplyAsync(1, Active);
        await ApplyAsync(2, Deleted);
        var version = (await ClusterAsync())!["metadata"]!["resourceVersion"]!.ToString();

        Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(await ApplyAsync(2, Deleted));

        Assert.Equal(version, (await ClusterAsync())!["metadata"]!["resourceVersion"]!.ToString());
    }

    [Fact]
    public async Task Stop_without_a_cluster_creates_nothing()
    {
        Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(await ApplyAsync(2, Deleted));

        Assert.Null(await ClusterAsync());
    }

    [Fact]
    public async Task Restore_starts_the_same_cluster()
    {
        await ApplyAsync(1, Active);
        var uid = (await ClusterAsync())!["metadata"]!["uid"]!.ToString();
        await ApplyAsync(2, Deleted);

        var restored = Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(await ApplyAsync(3, Active));

        Assert.Single(restored.Endpoints);
        await AssertRunningAsync(3);
        Assert.Equal("off", await AnnotationAsync(Hibernation));
        Assert.Equal(uid, (await ClusterAsync())!["metadata"]!["uid"]!.ToString());
    }

    [Fact]
    public async Task Running_cluster_gets_no_annotation_about_hibernation()
    {
        await ApplyAsync(1, Active);
        await ApplyAsync(2, Active);

        Assert.Null(await AnnotationAsync(Hibernation));
        Assert.Null(await AnnotationAsync(StoppedGeneration));
    }

    /// <summary>An administrator hibernated the cluster in Kubernetes, and vPole does not end that.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Apply_keeps_a_hibernation_that_vPole_did_not_ask_for(bool afterARestore)
    {
        await ApplyAsync(1, Active);
        if (afterARestore)
        {
            await ApplyAsync(2, Deleted);
            await ApplyAsync(3, Active);
        }

        await AnnotateAsync(Hibernation, "on");
        await ApplyAsync(4, Active);

        Assert.Equal("on", await AnnotationAsync(Hibernation));
        Assert.Null(await AnnotationAsync(StoppedGeneration));
    }

    /// <summary>It was hibernated before the deletion, so the restore gives back exactly that.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restore_keeps_a_hibernation_from_before_the_deletion(bool stoppedTwice)
    {
        await ApplyAsync(1, Active);
        await AnnotateAsync(Hibernation, "on");
        await ApplyAsync(2, Deleted);
        await AssertStoppedAsync(2);
        if (stoppedTwice)
            await ApplyAsync(3, Deleted);

        await ApplyAsync(4, Active);

        Assert.Equal("on", await AnnotationAsync(Hibernation));
        Assert.Null(await AnnotationAsync(StoppedGeneration));
        Assert.Null(await AnnotationAsync(HibernatedBefore));

        // The administrator ends it, and the next deletion is an ordinary one again.
        await AnnotateAsync(Hibernation, "off");
        await ApplyAsync(5, Deleted);
        await ApplyAsync(6, Active);
        await AssertRunningAsync(6);
    }

    /// <summary>Somebody started the deleted cluster in Kubernetes. The next stop is then only one of vPole.</summary>
    [Fact]
    public async Task Start_during_the_deletion_ends_the_earlier_hibernation()
    {
        await ApplyAsync(1, Active);
        await AnnotateAsync(Hibernation, "on");
        await ApplyAsync(2, Deleted);
        await AnnotateAsync(Hibernation, "off");

        await ApplyAsync(2, Deleted);
        await AssertStoppedAsync(2);
        await ApplyAsync(3, Active);

        await AssertRunningAsync(3);
    }

    [Fact]
    public async Task Late_applies_do_not_start_a_stopped_cluster()
    {
        await ApplyAsync(1, Active);
        await ApplyAsync(4, Deleted);

        // They read the cluster before the second deletion: an ordinary change, then the restore before it.
        foreach (var generation in new long[] { 2, 3 })
        {
            var late = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(await ApplyAsync(generation, Active));
            Assert.Equal("PostgresStoppedLater", late.FailureCode);
            Assert.True(late.Retryable);
            await AssertStoppedAsync(4);
        }
    }

    [Fact]
    public async Task Late_stop_does_not_end_a_restored_cluster()
    {
        await ApplyAsync(1, Active);
        await ApplyAsync(2, Deleted);
        await ApplyAsync(3, Active);

        var late = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(await ApplyAsync(2, Deleted));

        Assert.Equal("PostgresStartedLater", late.FailureCode);
        await AssertRunningAsync(3);
    }

    /// <summary>The late stop has read the running cluster before the restore, and writes after it.</summary>
    [Fact]
    public async Task Stop_that_a_restore_overtakes_does_not_end_the_restored_cluster()
    {
        await ApplyAsync(1, Active);
        var gate = api.Gate(request => request.Is("patch", "clusters", Name));
        var late = ApplyAsync(2, Deleted);
        await gate.Reached;
        await ApplyAsync(3, Active);
        gate.Release();

        Assert.Equal(
            "PostgresStartedLater",
            Assert.IsType<ResourceDeploymentAdapterResult.Failed>(await late).FailureCode);
        await AssertRunningAsync(3);
    }

    [Fact]
    public async Task Apply_that_creates_after_the_stop_stops_the_cluster_again()
    {
        await ApplyAsync(2, Deleted);
        Assert.Null(await ClusterAsync());

        await ApplyAsync(1, Active, Deleted);

        await AssertStoppedAsync(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Apply_that_creates_after_the_removal_removes_what_it_wrote(bool documentIsGone)
    {
        var result = await ApplyAsync(1, Active, documentIsGone ? null : Purging);

        Assert.Equal("PostgresNotActive", Assert.IsType<ResourceDeploymentAdapterResult.Failed>(result).FailureCode);
        Assert.Null(await ClusterAsync());
    }

    [Fact]
    public async Task Stop_after_the_erasure_started_changes_nothing()
    {
        await ApplyAsync(1, Active);

        var late = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(await ApplyAsync(2, Purging));

        Assert.Equal("PostgresNotActive", late.FailureCode);
        await AssertRunningAsync(1);
    }

    [Fact]
    public async Task Stop_waits_out_the_writes_of_the_operator()
    {
        await ApplyAsync(1, Active);
        api.Fail(request => request.Is("patch", "clusters", Name), HttpStatusCode.Conflict);

        Assert.IsType<ResourceDeploymentAdapterResult.Succeeded>(await ApplyAsync(2, Deleted));

        await AssertStoppedAsync(2);
    }

    [Fact]
    public async Task Stop_that_the_cluster_refuses_reaches_the_reconciler()
    {
        await ApplyAsync(1, Active);
        api.Fail(request => request.Is("patch", "clusters", Name), HttpStatusCode.ServiceUnavailable);

        await Assert.ThrowsAsync<HttpOperationException>(() => ApplyAsync(2, Deleted));

        await AssertRunningAsync(1);
    }

    [Fact]
    public async Task Stop_leaves_the_cluster_of_another_deployment_alone()
    {
        await ApplyAsync(1, Active);
        await PatchAsync(new { metadata = new { labels = Pair("vpole.cloud/resource-deployment-id", "another") } });

        var refused = Assert.IsType<ResourceDeploymentAdapterResult.Failed>(await ApplyAsync(2, Deleted));

        Assert.Equal("KubernetesOwnershipConflict", refused.FailureCode);
        await AssertRunningAsync(1);
    }

    /// <param name="read">What the apply reads, one after the other. The last one stays.</param>
    private Task<ResourceDeploymentAdapterResult> ApplyAsync(long generation, params PostgresCluster?[] read)
    {
        var reads = new Queue<PostgresCluster?>(read);
        IResourceDeploymentAdapter adapter = new PostgresResourceDeploymentAdapter(
            (
                _, _,
                _) => Task.FromResult(
                (reads.Count > 1 ? reads.Dequeue() : reads.Peek()) is { } cluster
                    ? FSharpOption<PostgresCluster>.Some(cluster)
                    : FSharpOption<PostgresCluster>.None),
            (_, _) => Task.FromResult<EnsureManagedSecretProjectionOutcome>(
                new SecretProjectionReference("credentials", "projection", 1)),
            new PostgresClusterDeploymentManager(
                new PostgresSettings
                {
                    OperatorImage
                        = new PostgresImageSettings { Server = "ghcr.io", Name = "cloudnative-pg/postgresql" },
                }),
            new FixedKubernetesClientProvider(client),
            (request, _) =>
            {
                ingress.Add(request.Purpose);
                return Task.FromResult<ReconcileResourceIngressPolicyOutcome>(new ResourceIngressPolicyApplied());
            });
        return adapter.ApplyAsync(Context(generation));
    }

    private async Task<JsonNode?> ClusterAsync()
    {
        try
        {
            return JsonSerializer.SerializeToNode(
                await client.CustomObjects.GetNamespacedCustomObjectAsync(
                    "postgresql.cnpg.io",
                    "v1",
                    Namespace,
                    "clusters",
                    Name));
        }
        catch (HttpOperationException error) when (error.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<string?> AnnotationAsync(string key) =>
        (await ClusterAsync())!["metadata"]!["annotations"]?[key]?.ToString();

    private async Task AssertStoppedAsync(long generation)
    {
        Assert.Equal("on", await AnnotationAsync(Hibernation));
        Assert.Equal(generation.ToString(), await AnnotationAsync(StoppedGeneration));
    }

    private async Task AssertRunningAsync(long generation)
    {
        Assert.NotEqual("on", await AnnotationAsync(Hibernation));
        Assert.Null(await AnnotationAsync(StoppedGeneration));
        Assert.Equal(
            generation.ToString(),
            (await ClusterAsync())!["metadata"]!["labels"]![AppliedGeneration]!.ToString());
    }

    private Task AnnotateAsync(string key, string value) =>
        PatchAsync(new { metadata = new { annotations = Pair(key, value) } });

    private Task PatchAsync(object patch) => client.CustomObjects.PatchNamespacedCustomObjectAsync(
        new k8s.Models.V1Patch(JsonSerializer.Serialize(patch), k8s.Models.V1Patch.PatchType.MergePatch),
        "postgresql.cnpg.io",
        "v1",
        Namespace,
        "clusters",
        Name);

    private static Dictionary<string, string> Pair(string key, string value) => new() { [key] = value };

    private static ResourceDeploymentReconciliationContext Context(long generation) => new(
        new ResourceDeploymentReconciliationSnapshot(
            DeploymentId,
            Active.TenantId,
            PostgresResourceDeployment.ResourceType,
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
