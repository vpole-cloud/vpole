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
            $"/api/v1/redis-services/{GuardedAction.NewId()}",
            RedisServicesPermissions.Delete,
            TenantRole.Member),
    };

    [Theory]
    [MemberData(nameof(Actions))]
    public Task Built_in_roles_receive_their_permissions(GuardedAction action) => AssertRoleMatrixAsync(action);
}
