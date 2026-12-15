// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.RedisServices.Application;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

[Collection(IntegrationTestCollection.Tenant2)]
public sealed class RedisServicesRoleMatrixTests(
    MongoReplicaSetFixture fixture
) : RoleMatrixTestBase(fixture)
{
    public static TheoryData<GuardedAction> Actions => new()
    {
        new GuardedAction(
            "list Redis services",
            "GET",
            "/api/v1/redis-services?pageNumber=1&pageSize=10",
            RedisServicesPermissions.Read,
            TenantRole.Viewer),
        new GuardedAction(
            "delete Redis service",
            "DELETE",
            $"/api/v1/redis-services/{RedisPlaceholder}",
            RedisServicesPermissions.Delete,
            TenantRole.Member),
    };

    private const string RedisPlaceholder = "{redis}";

    [Theory]
    [MemberData(nameof(Actions))]
    public Task Built_in_roles_receive_their_permissions(GuardedAction action) => AssertRoleMatrixAsync(action);

    protected override async Task<GuardedAction> PrepareAsync(GuardedAction action)
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("role-matrix"));
        var redis = await Fixture.Database.InsertRedisAsync(
            Data.TenantId,
            group.Id,
            "role-matrix",
            GuardedAction.NewId());
        return action with { Route = action.Route.Replace(RedisPlaceholder, redis.Id, StringComparison.Ordinal) };
    }
}
