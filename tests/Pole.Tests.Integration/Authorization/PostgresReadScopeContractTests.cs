// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using MongoDB.Driver;
using MongoDB.Bson;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Postgres.Application;
using Pole.Features.Postgres.Application.Common;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

[Collection(IntegrationTestCollection.Tenant4)]
public sealed class PostgresReadScopeContractTests(
    MongoReplicaSetFixture fixture
) : ResourceGroupReadScopeContractTestBase(fixture)
{
    private const string Route = "/api/v1/postgres";

    // Changes and deletions address the cluster by its name.
    private readonly Dictionary<string, string> _names = [];

    protected override string CollectionRoute => Route;

    protected override string ResourceNotFoundCode => "postgres.not-found";

    /// <summary>The list has no group filter; the read scope alone decides.</summary>
    protected override bool ListFiltersByResourceGroup => false;

    protected override bool CreatesByGroupName => true;

    protected override async Task<string> SeedResourceAsync(
        string tenantId,
        string resourceGroupId,
        string name)
    {
        var cluster = await Fixture.DbContext.InsertPostgresClusterAsync(tenantId, resourceGroupId, name);
        _names.Add(cluster.Id, name);
        return cluster.Id;
    }

    protected override Task<long> CountResourcesAsync(string tenantId) => Fixture.Database
        .PostgresClusters()
        .CountDocumentsAsync(cluster => cluster.TenantId == tenantId);

    protected override IEnumerable<string> ReadRoutes(string resourceId) => [$"{Route}/{resourceId}"];

    protected override async Task<string> StoredStateAsync(string tenantId, string resourceId)
    {
        var cluster = await Fixture.Database
            .PostgresClusters()
            .Find(item => item.TenantId == tenantId && item.Id == resourceId)
            .SingleAsync();
        return $"revision={cluster.Revision};lifecycle={cluster.Lifecycle.GetType().Name};" +
            $"instances={cluster.Spec.Instances};fence={cluster.PlanningFence}";
    }

    protected override IEnumerable<GuardedAction> Writes(string resourceId) =>
    [
        ProbeWrite(resourceId),
        new GuardedAction(
            "delete",
            "DELETE",
            $"{Route}/{_names[resourceId]}",
            PostgresPermissions.Delete,
            TenantRole.Member),
        new GuardedAction(
            "restore",
            "POST",
            $"{Route}/{_names[resourceId]}/restore",
            PostgresPermissions.Write,
            TenantRole.Member),
        new GuardedAction(
            "erase",
            "POST",
            $"{Route}/{_names[resourceId]}/erase",
            PostgresPermissions.Delete,
            TenantRole.Member),
        new GuardedAction(
            "read connection string",
            "GET",
            $"{Route}/{resourceId}/connection-string",
            PostgresPermissions.CredentialsRead,
            TenantRole.Admin),
        new GuardedAction(
            "rotate password",
            "PATCH",
            $"{Route}/{resourceId}/password",
            PostgresPermissions.CredentialsRotate,
            TenantRole.Admin,
            new { password = "synthetic-password-1" }),
    ];

    // A disk that shrinks is refused once the caller is authorized; it changes nothing.
    protected override GuardedAction ProbeWrite(string resourceId) => new(
        "update",
        "PUT",
        $"{Route}/{_names[resourceId]}",
        PostgresPermissions.Write,
        TenantRole.Member,
        new { storage = new { sizeGb = 1 } });

    protected override GuardedAction Create(string resourceGroupId) => new(
        "create",
        "POST",
        Route,
        PostgresPermissions.Write,
        TenantRole.Member,
        new
        {
            name = "scoped-create",
            resourceGroup = new[] { VisibleA, Hidden }.Single(group => group.Id == resourceGroupId).Name,
            version = 17,
            storage = new { sizeGb = 1, profile = "standard" },
            password = "synthetic-password-1",
        });

    /// <summary>Whoever may delete the cluster learns only how many connections they cannot see.</summary>
    [Fact]
    public async Task Connections_to_a_hidden_group_are_only_counted_before_a_deletion()
    {
        var id = await SeedResourceAsync(Data.TenantId, VisibleA.Id, "connected");
        foreach (var (name, group) in new[] { ("seen-link", VisibleA), ("secret-link", Hidden) })
            await Fixture.Database.InsertResourceConnectionAsync(
                Data.TenantId,
                name,
                ObjectId.GenerateNewId().ToString(),
                group.Id,
                id,
                VisibleA.Id,
                PostgresResourceDeployment.ResourceType.Value);
        GroupAccess.Select(Data.TenantId, VisibleA.Id);

        using var response = await Client.GetAsync($"{Route}/connected/deletion");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        var deletion = JsonDocument.Parse(body).RootElement;
        Assert.Equal(
            "seen-link",
            Assert.Single(deletion.GetProperty("visible").EnumerateArray()).GetProperty("name").GetString());
        Assert.Equal(1, deletion.GetProperty("hiddenCount").GetInt32());
        Assert.False(string.IsNullOrEmpty(deletion.GetProperty("confirmation").GetString()));
        Assert.DoesNotContain("secret-link", body);
        Assert.DoesNotContain(Hidden.Id, body);
    }
}
