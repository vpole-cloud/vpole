// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Nodes;
using k8s;
using k8s.Models;
using MongoDB.Bson;
using Pole.Features.Core.Kubernetes;
using Pole.Features.Postgres.Application.Kubernetes;
using Pole.Features.Postgres.Application.ManagedDatabases;
using Pole.Features.Postgres.Domain;
using Pole.Features.PrivateAccess.Contracts;
using Pole.Features.PrivateAccess.Runtime;
using Pole.Features.ResourceConnections.Application.Kubernetes;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceDeployments.Application.Kubernetes;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Application.Kubernetes;
using Pole.Features.ResourceGroups.Domain;
using Pole.Testing.Kubernetes;
using Pole.Workloads;
using Xunit;

namespace Pole.Tests.Integration.ResourceDeployments;

/// <summary>
///     The fence of a deleted PostgreSQL waits until the network is closed. It has to understand the policies that vPole
///     really writes: otherwise it never comes, or the applications connect again after it.
/// </summary>
public sealed class PostgresStopFencePolicyTests
{
    private const string Namespace = "pole-first";

    private static readonly RuntimeCell Cell = RuntimeCellFactory.Create(
        Id(),
        Id(),
        Id(),
        Id(),
        Namespace,
        new RuntimeCellFactory.CreateOptions(Id(), new DateTime(2026, 7, 27, 10, 0, 0, DateTimeKind.Utc)));

    private static readonly WorkloadIdentityLabels Pod = new(
        Cell.TenantId,
        Cell.ResourceGroupId,
        Cell.IsolationScopeId,
        Cell.Id,
        Cell.DeploymentTargetId,
        "Postgres",
        Id(),
        Id());

    [Theory]
    [InlineData("connection")]
    [InlineData("managed database")]
    [InlineData("private access")]
    public async Task Fence_waits_only_for_the_policies_that_let_somebody_else_in(string access)
    {
        var api = new FakeKubernetesApi().AddNamespace(Namespace)
            .RegisterCustomResource("postgresql.cnpg.io", "v1", "clusters", "Cluster");
        using var client = api.CreateClient();
        await CreateUnhealthyStoppedClusterAsync(client, api);
        foreach (var policy in RuntimeCellNetworkPolicyManifestBuilder.Build(Cell))
            api.Seed(policy);
        api.Seed(OfTheCluster(PostgresIngressPolicyDefinitions.Replication, 5432));
        api.Seed(OfTheCluster(PostgresIngressPolicyDefinitions.Operator, 5432, 8000));
        var open = access switch
        {
            "connection" => Connection(),
            "managed database" => ManagedDatabase(),
            "private access" => PrivateAccess(),
            _ => throw new ArgumentOutOfRangeException(nameof(access), access, null),
        };
        api.Seed(open);

        Assert.Equal(PostgresFenceOutcome.Unchanged, await AdvanceAsync(client));

        api.Delete<V1NetworkPolicy>(Namespace, open.Metadata.Name);
        Assert.Equal(PostgresFenceOutcome.Fenced, await AdvanceAsync(client));
    }

    private static async Task CreateUnhealthyStoppedClusterAsync(IKubernetes client, FakeKubernetesApi api)
    {
        var name = PostgresClusterKubernetesBuilder.buildResourceName(Pod.ResourceId);
        await client.CustomObjects.CreateNamespacedCustomObjectAsync(
            new
            {
                apiVersion = "postgresql.cnpg.io/v1",
                kind = "Cluster",
                metadata = new
                {
                    name,
                    labels = Pod.ToDictionary(),
                    annotations = new Dictionary<string, string>
                    {
                        [PostgresHibernation.Annotation] = PostgresHibernation.On,
                        [PostgresHibernation.StoppedGenerationKey] = "2",
                    },
                },
            },
            "postgresql.cnpg.io",
            "v1",
            Namespace,
            "clusters");
        api.Modify(
            "postgresql.cnpg.io/v1",
            "clusters",
            Namespace,
            name,
            cluster => cluster["status"] = new JsonObject
            {
                ["conditions"] = new JsonArray(
                    new JsonObject { ["type"] = PostgresHibernation.Annotation, ["reason"] = "WaitingForHealthy" }),
            });
        api.Seed(
            new V1Pod
            {
                Metadata = new V1ObjectMeta
                {
                    Name = $"{name}-1", NamespaceProperty = Namespace, Labels = Pod.ToDictionary(),
                },
                Spec = new V1PodSpec { Containers = [new V1Container { Name = "postgres", Image = "postgres" }] },
            });
    }

    private static Task<PostgresFenceOutcome> AdvanceAsync(IKubernetes client) => PostgresStopFence.advance(
        client,
        new PostgresClusterStop(Pod.ResourceId, Namespace, Pod.ResourceDeploymentId, 2),
        new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero),
        1,
        CancellationToken.None);

    private static V1NetworkPolicy OfTheCluster(ResourceIngressPolicyDefinition definition, params int[] ports) =>
        ResourceIngressPolicyManifestBuilder.Build(
            new ResourceIngressPolicyRequest(
                Pod.TenantId,
                definition.ResourceType,
                Pod.ResourceId,
                Pod.ResourceDeploymentId,
                Pod.RuntimeCellId,
                Pod.DeploymentTargetId,
                Namespace,
                definition.Purpose,
                1,
                1,
                [.. ports.Select(NetworkPort.Create)]),
            new ResourceIngressPolicyPodSource(Namespace, [.. Pod.ToDictionary()]),
            definition);

    private static V1NetworkPolicy Connection()
    {
        var snapshot = ConnectionTargetSnapshot.Create(
            Pod.DeploymentTargetId,
            Pod.ResourceDeploymentId,
            Pod.RuntimeCellId,
            Namespace,
            "orders-rw",
            5432,
            5432,
            new ConnectionSourcePlacement(Id(), Pod.RuntimeCellId, Namespace));
        return ResourceConnectionPolicyManifestBuilder.Build(
            ResourceConnectionFactory.Create(
                Id(),
                Pod.TenantId,
                "shop-orders",
                ResourceTypeId.Create("pole/web-service"),
                Id(),
                Pod.ResourceGroupId,
                ResourceTypeId.Create("pole/postgres"),
                Pod.ResourceId,
                Pod.ResourceGroupId,
                "postgres",
                snapshot),
            snapshot);
    }

    private static V1NetworkPolicy ManagedDatabase()
    {
        var owner = Id();
        var claim = PostgresManagedDatabase.Create(
            Pod.TenantId,
            Pod.ResourceId,
            new PostgresDatabaseOwner("pole/seaweedfs", owner),
            new PostgresDatabaseSource(Pod.ResourceGroupId, Pod.IsolationScopeId, Pod.DeploymentTargetId, "filer"),
            new PostgresDatabaseTarget(Pod.ResourceDeploymentId, Pod.DeploymentTargetId, Pod.RuntimeCellId, Namespace),
            Id(),
            DateTime.UtcNow);
        return PostgresManagedDatabaseManifests.networkPolicy(
            claim,
            [
                new ResourceDeploymentRuntimePlacementDto(
                    Id(),
                    owner,
                    Pod.RuntimeCellId,
                    Pod.DeploymentTargetId,
                    Namespace,
                    DeploymentRevision: 1,
                    DesiredGeneration: 1,
                    new ResourceDeploymentComputeConfiguration(
                        Id(),
                        Pod.DeploymentTargetId,
                        "Default",
                        new ResourceDeploymentComputeResourceValues(250, 256),
                        new ResourceDeploymentComputeResourceValues(1000, 1024),
                        ComputeArchitecture.Any,
                        [],
                        [],
                        [],
                        [],
                        [],
                        RuntimeClassName: null),
                    ResourceDeploymentStatus.Applied,
                    ResourceDeploymentDesiredOperation.Apply,
                    Pod.IsolationScopeId,
                    ServesAppliedGeneration: true),
            ]);
    }

    private static V1NetworkPolicy PrivateAccess() => PrivateAccessGatewayManifest.BuildDestinationIngress(
        new PrivateAccessGatewayIdentity(Pod.TenantId, Pod.DeploymentTargetId, Id(), 1, 1),
        new PrivateAccessGatewayEndpoint(
            "postgres",
            Pod.RuntimeCellId,
            Pod.ResourceDeploymentId,
            Namespace,
            "database",
            NetworkPort.Create(5432),
            NetworkPort.Create(5432)));

    private static string Id() => ObjectId.GenerateNewId().ToString();
}
