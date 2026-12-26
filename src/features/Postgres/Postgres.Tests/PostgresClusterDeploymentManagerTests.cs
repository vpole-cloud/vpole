// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Nodes;
using k8s.Models;
using Microsoft.FSharp.Core;
using Pole.Features.Core.Kubernetes;
using Pole.Features.Postgres.Application.Common;
using Pole.Features.Postgres.Application.Kubernetes;
using Pole.Features.Postgres.Domain;
using Pole.Features.Secrets.Contracts;
using Pole.Testing.Kubernetes;
using Xunit;

namespace Pole.Features.Postgres.Tests;

/// <summary>
/// The CNPG Cluster lifecycle against a stateful API. The projected credentials Secret belongs to the
/// Secrets feature: the manager only references it and never reads, writes or deletes it.
/// </summary>
[Trait("Layer", "Fast")]
[Trait("Feature", "Postgres")]
public sealed class PostgresClusterDeploymentManagerTests
{
    private const string Namespace = "pole-data";
    private const string ProjectionName = "pole-secret-projection-deployment-a";

    private static readonly PostgresCluster Cluster = PostgresCluster.Create(
        TestData.TenantId,
        "orders",
        "507f1f77bcf86cd799439012",
        17,
        TestData.DefaultStorageProfileId,
        new CreatePostgresClusterOptions(
            FSharpOption<string>.Some("507f1f77bcf86cd799439013"),
            1,
            20,
            PostgresReplicationMode.Asynchronous));

    private static readonly string ResourceName = PostgresClusterKubernetesBuilder.buildResourceName(Cluster.Id);

    private readonly IPostgresClusterDeploymentManager _manager = new PostgresClusterDeploymentManager(
        new PostgresSettings
        {
            OperatorImage = new PostgresImageSettings { Server = "ghcr.io", Name = "cloudnative-pg/postgresql" },
        });

    [Fact]
    public async Task Apply_creates_a_cluster_on_the_projected_secret_and_reapply_replaces_it_in_place()
    {
        var api = CreateApi();
        using var client = api.CreateClient();

        await ApplyAsync(client, Metadata(generation: 1));
        var created = Stored(api);
        api.Modify(
            "postgresql.cnpg.io/v1",
            "clusters",
            Namespace,
            ResourceName,
            cluster => cluster["status"] = new JsonObject { ["readyInstances"] = 1 });
        await ApplyAsync(client, Metadata(generation: 2, runtimeCellId: "cell-b"));
        var replaced = Stored(api);

        Assert.Equal(ProjectionName, replaced["spec"]!["superuserSecret"]!["name"]!.GetValue<string>());
        Assert.Equal(Metadata(created)["uid"]!.GetValue<string>(), Metadata(replaced)["uid"]!.GetValue<string>());
        var labels = Metadata(replaced)["labels"]!;
        Assert.Equal("cell-b", labels["vpole.cloud/runtime-cell-id"]!.GetValue<string>());
        Assert.Equal("scope", labels["vpole.cloud/isolation-scope-id"]!.GetValue<string>());
        Assert.Equal("deployment", labels["vpole.cloud/resource-deployment-id"]!.GetValue<string>());
        Assert.Equal(1, replaced["status"]!["readyInstances"]!.GetValue<int>());
        Assert.DoesNotContain(api.Requests, request => request.Resource == "secrets");
    }

    [Fact]
    public async Task Delete_removes_the_cluster_leaves_the_projected_secret_and_tolerates_a_missing_cluster()
    {
        var api = CreateApi();
        api.Seed(new V1Secret { Metadata = new V1ObjectMeta { Name = ProjectionName, NamespaceProperty = Namespace } });
        using var client = api.CreateClient();
        await ApplyAsync(client, Metadata(generation: 1));

        await _manager.DeleteAsync(client, Cluster.Id, Namespace, CancellationToken.None);
        await _manager.DeleteAsync(client, Cluster.Id, Namespace, CancellationToken.None);

        Assert.Null(api.Get("postgresql.cnpg.io/v1", "clusters", Namespace, ResourceName));
        Assert.NotNull(api.Get<V1Secret>(Namespace, ProjectionName));
        Assert.DoesNotContain(api.Requests, request => request.Resource == "secrets");
    }

    private static FakeKubernetesApi CreateApi() => new FakeKubernetesApi().AddNamespace(Namespace)
        .RegisterCustomResource("postgresql.cnpg.io", "v1", "clusters", "Cluster");

    private static JsonObject Stored(FakeKubernetesApi api) =>
        api.Get("postgresql.cnpg.io/v1", "clusters", Namespace, ResourceName) ??
        throw new InvalidOperationException("The CNPG Cluster was not stored.");

    private static JsonNode Metadata(JsonObject cluster) => cluster["metadata"]!;

    private Task ApplyAsync(k8s.IKubernetes client, PostgresResourceDeploymentMetadata metadata) => _manager.ApplyAsync(
        client,
        Cluster,
        new SecretProjectionReference("507f1f77bcf86cd799439014", ProjectionName, 2),
        Namespace,
        "standard",
        new KubernetesComputeConfiguration(
            new KubernetesComputeResourceValues(250, 256),
            new KubernetesComputeResourceValues(1000, 1024),
            ComputeArchitecture.Any,
            [],
            [],
            [],
            [],
            [],
            null),
        metadata,
        CancellationToken.None);

    private static PostgresResourceDeploymentMetadata Metadata(long generation, string runtimeCellId = "cell") => new(
        "deployment",
        "scope",
        runtimeCellId,
        TestData.DefaultDeploymentTargetId,
        generation);
}
