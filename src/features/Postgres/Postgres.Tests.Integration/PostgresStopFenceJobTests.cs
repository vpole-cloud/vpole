// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json.Nodes;
using k8s.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.FSharp.Core;
using MongoDB.Bson;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Postgres.Application.Commands;
using Pole.Features.Postgres.Application.Kubernetes;
using Pole.Features.Postgres.Application.Lifecycle;
using Pole.Features.Postgres.Domain;
using Pole.Features.Postgres.Tests.Integration.Infrastructure;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Mediator;
using Pole.Testing.Kubernetes;
using Xunit;

namespace Pole.Features.Postgres.Tests.Integration;

/// <summary>The job that sets and lifts the fence of deleted clusters. PostgresStopTests has the rules of the fence.</summary>
public sealed class PostgresStopFenceJobTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private const string Namespace = "pole-data";
    private const string Fence = "cnpg.io/fencedInstances";

    private readonly FakeKubernetesClientProvider targets = new();
    private readonly SettableTime time = new();
    private LoadResourceDeploymentRuntimePlacements? loadPlacements;

    protected override void ConfigureServices(IServiceCollection services)
    {
        services.Replace(ServiceDescriptor.Singleton<TimeProvider>(time));
        services.Replace(ServiceDescriptor.Singleton<IKubernetesClientProvider>(targets));
        var load = services.Last(item => item.ServiceType == typeof(LoadResourceDeploymentRuntimePlacements))
            .ImplementationFactory!;
        services.AddScoped<LoadResourceDeploymentRuntimePlacements>(provider =>
            loadPlacements ?? (LoadResourceDeploymentRuntimePlacements)load(provider));
    }

    [Fact]
    public async Task Deleted_cluster_that_cannot_stop_is_fenced_and_a_later_run_lifts_the_fence()
    {
        var group = await DbContext.InsertResourceGroupAsync(PostgresTestData.SeedResourceGroup());
        _ = (await Mediator.Send(PostgresTestData.CreatePostgres(group.Name))).AssertSaved();
        var cluster = await DbContext.Postgres.Find(_ => true).SingleAsync();
        var running = await DeploymentAsync(cluster.Id);
        var api = targets.Add(running.ResolvedPlacement.DeploymentTargetId);
        api.AddNamespace(running.ResolvedPlacement.KubernetesNamespace);

        _ = (await Mediator.Send(new DeletePostgres(PostgresTestData.TenantId, cluster.Name, null, null, null)))
            .AssertSaved();
        var stopping = await DeploymentAsync(cluster.Id);
        Seed(api, running.ResolvedPlacement.KubernetesNamespace, cluster.Id, stopping.Id, stopping.DesiredGeneration);

        await RunJobAsync();
        Assert.True(IsFenced(api, running.ResolvedPlacement.KubernetesNamespace, cluster.Id));
        await RunJobAsync();
        Assert.True(IsFenced(api, running.ResolvedPlacement.KubernetesNamespace, cluster.Id));

        time.Advance(PostgresStopFence.Duration);
        await RunJobAsync();
        Assert.False(IsFenced(api, running.ResolvedPlacement.KubernetesNamespace, cluster.Id));
    }

    [Fact]
    public async Task Target_that_does_not_answer_does_not_keep_the_fences_of_the_others()
    {
        var clusters = new List<PostgresCluster>();
        for (var i = 0; i < 5; i++)
            clusters.Add(Deleted($"orders-{i}"));
        // It is not deleted, so the job does not look at it.
        var active = Create("active");
        await DbContext.Postgres.InsertManyAsync([.. clusters, active]);
        string[] names = ["silent", "silent", "disabled", "answers", "answers"];
        loadPlacements = (request, _) => Task.FromResult<IReadOnlyList<ResourceDeploymentRuntimePlacementDto>>(
        [
            .. clusters.Zip(names)
                .Where(pair => request.ResourceIds.Contains(pair.First.Id))
                .Select(pair => Placement(pair.First.Id, pair.Second)),
        ]);
        var silent = targets.Add("silent");
        silent.Disconnect();
        targets.Fail(
            "disabled",
            new DeploymentTargetUnavailableException("disabled", DeploymentTargetUnavailableReason.Disabled));
        var answers = targets.Add("answers");
        answers.AddNamespace(Namespace);
        foreach (var cluster in clusters.Skip(3))
            Seed(answers, Namespace, cluster.Id, cluster.Id, 2);
        // One cluster that Kubernetes refuses does not stop the next one of the same target.
        answers.Fail(
            request => request.Is("get", "clusters", ResourceName(clusters[3].Id)),
            HttpStatusCode.InternalServerError);

        await RunJobAsync();

        Assert.False(IsFenced(answers, Namespace, clusters[3].Id));
        Assert.True(IsFenced(answers, Namespace, clusters[4].Id));
        // The second cluster of the silent target waits for the next run.
        Assert.Single(silent.Requests);

        await RunJobAsync();
        Assert.True(IsFenced(answers, Namespace, clusters[3].Id));
    }

    /// <summary>The unreadable one comes first in every run, so it must not hide the fence of the next one.</summary>
    [Theory]
    [InlineData("{}")]
    [InlineData("""{"metadata":"damaged"}""")]
    [InlineData("not JSON")]
    public async Task Cluster_that_cannot_be_read_does_not_keep_the_fence_of_the_next_one(string body)
    {
        PostgresCluster[] clusters = [Deleted("orders-1"), Deleted("orders-2")];
        await DbContext.Postgres.InsertManyAsync(clusters);
        loadPlacements = (request, _) => Task.FromResult<IReadOnlyList<ResourceDeploymentRuntimePlacementDto>>(
        [
            .. clusters.Where(item => request.ResourceIds.Contains(item.Id)).Select(item => Placement(item.Id, "one"))
        ]);
        var api = targets.Add("one");
        api.AddNamespace(Namespace);
        foreach (var cluster in clusters)
            Seed(api, Namespace, cluster.Id, cluster.Id, 2);
        await RunJobAsync();
        Assert.True(IsFenced(api, Namespace, clusters[1].Id));
        api.Respond(
            request => request.Is("get", "clusters", ResourceName(clusters[0].Id)),
            HttpStatusCode.OK,
            body,
            int.MaxValue);

        time.Advance(PostgresStopFence.Duration);
        await RunJobAsync();

        Assert.True(IsFenced(api, Namespace, clusters[0].Id));
        Assert.False(IsFenced(api, Namespace, clusters[1].Id));
    }

    private async Task RunJobAsync()
    {
        using var scope = Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PostgresStopFenceJob>().ProcessAsync(CancellationToken.None);
    }

    private Task<ResourceDeployment> DeploymentAsync(string clusterId) => DbContext.ResourceDeployments
        .Find(deployment => deployment.ResourceId == clusterId)
        .SingleAsync();

    private static string ResourceName(string clusterId) =>
        PostgresClusterKubernetesBuilder.buildResourceName(clusterId);

    private static PostgresCluster Create(string name) => PostgresCluster.Create(
        PostgresTestData.TenantId,
        name,
        ObjectId.GenerateNewId().ToString(),
        17,
        ObjectId.GenerateNewId().ToString(),
        new CreatePostgresClusterOptions(
            FSharpOption<string>.Some(ObjectId.GenerateNewId().ToString()),
            1,
            10,
            PostgresReplicationMode.Asynchronous));

    private static PostgresCluster Deleted(string name) =>
        Create(name).BeginDeletion(DateTime.UtcNow, TimeSpan.FromDays(7));

    private static ResourceDeploymentRuntimePlacementDto Placement(string clusterId, string target) => new(
        clusterId,
        clusterId,
        RuntimeCellId: "cell",
        target,
        Namespace,
        DeploymentRevision: 2,
        DesiredGeneration: 2,
        Compute: null!,
        ResourceDeploymentStatus.Applied,
        ResourceDeploymentDesiredOperation.Apply,
        IsolationScopeId: "scope",
        ServesAppliedGeneration: true);

    /// <summary>A stopped cluster that waits to be healthy, with one pod in a closed network.</summary>
    private static void Seed(
        FakeKubernetesApi api,
        string ns,
        string clusterId,
        string deploymentId,
        long generation)
    {
        var labels = new Dictionary<string, string> { [PoleMetadataKeys.ResourceDeploymentId] = deploymentId };
        if (api.List<V1NetworkPolicy>(ns).Count == 0)
        {
            api.RegisterCustomResource("postgresql.cnpg.io", "v1", "clusters", "Cluster");
            api.Seed(
                new V1NetworkPolicy
                {
                    Metadata = new V1ObjectMeta { Name = "pole-default-deny-ingress", NamespaceProperty = ns },
                    Spec = new V1NetworkPolicySpec { PodSelector = new V1LabelSelector(), PolicyTypes = ["Ingress"] },
                });
        }

        api.Seed(
            new V1Pod
            {
                Metadata = new V1ObjectMeta
                    { Name = $"{ResourceName(clusterId)}-1", NamespaceProperty = ns, Labels = labels },
                Spec = new V1PodSpec { Containers = [new V1Container { Name = "postgres", Image = "postgres" }] },
            });
        api.Seed(
            new JsonObject
            {
                ["apiVersion"] = "postgresql.cnpg.io/v1",
                ["kind"] = "Cluster",
                ["metadata"] = new JsonObject
                {
                    ["name"] = ResourceName(clusterId),
                    ["namespace"] = ns,
                    ["labels"] = new JsonObject { [PoleMetadataKeys.ResourceDeploymentId] = deploymentId },
                    ["annotations"] = new JsonObject
                    {
                        [PostgresHibernation.Annotation] = PostgresHibernation.On,
                        [PostgresHibernation.StoppedGenerationKey] = generation.ToString(),
                    },
                },
                ["status"] = new JsonObject
                {
                    ["conditions"] = new JsonArray(
                        new JsonObject
                        {
                            ["type"] = PostgresHibernation.Annotation,
                            ["reason"] = "WaitingForHealthy",
                        }),
                },
            });
    }

    private static bool IsFenced(
        FakeKubernetesApi api,
        string ns,
        string clusterId) =>
        api.Get("postgresql.cnpg.io/v1", "clusters", ns, ResourceName(clusterId))!["metadata"]!["annotations"]![Fence]
            is not null;

    private sealed class SettableTime : TimeProvider
    {
        private TimeSpan offset;

        public void Advance(TimeSpan by) => offset += by;

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + offset;
    }
}
