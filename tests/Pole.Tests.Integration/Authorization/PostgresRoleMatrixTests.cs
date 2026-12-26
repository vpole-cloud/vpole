// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.Postgres.Application;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

[Collection(IntegrationTestCollection.Tenant1)]
public sealed class PostgresRoleMatrixTests(
    MongoReplicaSetFixture fixture
) : RoleMatrixTestBase(fixture)
{
    public static TheoryData<GuardedAction> Actions =>
        new()
        {
            new GuardedAction(
                "read administrator connection string",
                "GET",
                $"/api/v1/postgres/{ClusterPlaceholder}/connection-string",
                PostgresPermissions.CredentialsRead,
                TenantRole.Admin),
            new GuardedAction(
                "rotate administrator password",
                "PATCH",
                $"/api/v1/postgres/{ClusterPlaceholder}/password",
                PostgresPermissions.CredentialsRotate,
                TenantRole.Admin,
                new { password = "synthetic-password" }),
            new GuardedAction(
                "list clusters",
                "GET",
                "/api/v1/postgres?PageNumber=1&PageSize=10",
                PostgresPermissions.Read,
                TenantRole.Viewer),
        };

    private const string ClusterPlaceholder = "{cluster}";

    [Theory]
    [MemberData(nameof(Actions))]
    public Task Built_in_roles_receive_their_permissions(GuardedAction action) => AssertRoleMatrixAsync(action);

    protected override async Task<GuardedAction> PrepareAsync(GuardedAction action)
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("role-matrix"));
        var cluster = await Fixture.DbContext.InsertPostgresClusterAsync(Data.TenantId, group.Id, "role-matrix");
        return action with { Route = action.Route.Replace(ClusterPlaceholder, cluster.Id, StringComparison.Ordinal) };
    }
}
