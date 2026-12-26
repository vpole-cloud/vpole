// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Postgres.Application;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

[Collection(IntegrationTestCollection.Tenant4)]
public sealed class PostgresReadScopeContractTests(
    MongoReplicaSetFixture fixture
) : ResourceGroupReadScopeContractTestBase(fixture)
{
    private const string Route = "/api/v1/postgres";
    private const long StaleRevision = 999;

    protected override string CollectionRoute => Route;

    protected override string ResourceNotFoundCode => "postgres.not-found";

    /// <summary>The list has no group filter; the read scope alone decides.</summary>
    protected override bool ListFiltersByResourceGroup => false;

    protected override async Task<string> SeedResourceAsync(
        string tenantId,
        string resourceGroupId,
        string name) => (await Fixture.DbContext.InsertPostgresClusterAsync(tenantId, resourceGroupId, name)).Id;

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
        new GuardedAction("delete", "DELETE", $"{Route}/{resourceId}", PostgresPermissions.Delete, TenantRole.Member),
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

    // A stale expected revision is a conflict once the caller is authorized; it changes nothing.
    protected override GuardedAction ProbeWrite(string resourceId) => new(
        "update",
        "PUT",
        $"{Route}/{resourceId}",
        PostgresPermissions.Write,
        TenantRole.Member,
        new { expectedRevision = StaleRevision });

    protected override GuardedAction Create(string resourceGroupId) => new(
        "create",
        "POST",
        Route,
        PostgresPermissions.Write,
        TenantRole.Member,
        new
        {
            name = "scoped-create",
            resourceGroupId,
            version = 17,
            storageProfileId = ObjectId.GenerateNewId().ToString(),
            password = "synthetic-password-1",
        });
}
