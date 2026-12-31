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
    public static TheoryData<GuardedAction> Actions =>
        new()
        {
            new GuardedAction(
                "list Redis services",
                "GET",
                "/api/v1/redis-services?pageNumber=1&pageSize=10",
                RedisServicesPermissions.Read,
                TenantRole.Viewer),
            // The group exists and the storage profile does not, so a permitted creation still changes nothing.
            new GuardedAction(
                "create Redis service",
                "POST",
                "/api/v1/redis-services",
                RedisServicesPermissions.Write,
                TenantRole.Member,
                new
                {
                    name = "created",
                    resourceGroup = "role-matrix",
                    storage = new { sizeGb = 1, profile = "missing" },
                    tags = Array.Empty<string>(),
                }),
            // The storage profile is not the one of the service, so a permitted change is refused and changes nothing.
            new GuardedAction(
                "update Redis service",
                "PUT",
                "/api/v1/redis-services/role-matrix",
                RedisServicesPermissions.Write,
                TenantRole.Member,
                new
                {
                    tags = Array.Empty<string>(),
                    storage = new { sizeGb = 1, profile = "missing" },
                }),
            new GuardedAction(
                "delete Redis service",
                "DELETE",
                "/api/v1/redis-services/role-matrix",
                RedisServicesPermissions.Delete,
                TenantRole.Member),
            // The service is not deleted, so a permitted restore or erasure is refused and changes nothing.
            new GuardedAction(
                "restore Redis service",
                "POST",
                "/api/v1/redis-services/role-matrix/restore",
                RedisServicesPermissions.Write,
                TenantRole.Member),
            new GuardedAction(
                "erase Redis service",
                "POST",
                "/api/v1/redis-services/role-matrix/erase",
                RedisServicesPermissions.Delete,
                TenantRole.Member),
            new GuardedAction(
                "read what deleting a Redis service removes",
                "GET",
                "/api/v1/redis-services/role-matrix/deletion",
                RedisServicesPermissions.Delete,
                TenantRole.Member),
        };

    [Theory]
    [MemberData(nameof(Actions))]
    public Task Built_in_roles_receive_their_permissions(GuardedAction action) => AssertRoleMatrixAsync(action);

    protected override async Task<GuardedAction> PrepareAsync(GuardedAction action)
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("role-matrix"));
        await Fixture.Database.InsertRedisAsync(Data.TenantId, group.Id, "role-matrix", GuardedAction.NewId());
        return action;
    }
}
