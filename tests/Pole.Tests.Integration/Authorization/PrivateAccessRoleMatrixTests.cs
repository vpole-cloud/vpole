// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.PrivateAccess.Application;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

[Collection(IntegrationTestCollection.Tenant3)]
public sealed class PrivateAccessRoleMatrixTests(
    MongoReplicaSetFixture fixture
) : RoleMatrixTestBase(fixture)
{
    public static TheoryData<GuardedAction> Actions =>
        new()
        {
            new GuardedAction(
                "list tenant grants",
                "GET",
                "/api/v1/private-access/grants/manage",
                PrivateAccessPermissions.GrantsManage,
                TenantRole.Admin),
            new GuardedAction(
                "create grant",
                "POST",
                "/api/v1/private-access/grants",
                PrivateAccessPermissions.GrantsManage,
                TenantRole.Admin,
                new
                {
                    subjectUserId = "someone",
                    resourceType = "pole/redis",
                    resourceId = GuardedAction.NewId(),
                    resourceDeploymentId = GuardedAction.NewId(),
                    endpointId = "redis",
                    expiresAtUtc = "2030-01-01T00:00:00Z",
                }),
            new GuardedAction(
                "revoke grant",
                "DELETE",
                $"/api/v1/private-access/grants/{GuardedAction.NewId()}",
                PrivateAccessPermissions.GrantsManage,
                TenantRole.Admin),
            new GuardedAction(
                "get grant",
                "GET",
                $"/api/v1/private-access/grants/{GuardedAction.NewId()}",
                PrivateAccessPermissions.GrantsRead,
                TenantRole.Viewer),
            new GuardedAction(
                "create session",
                "POST",
                $"/api/v1/private-access/grants/{GuardedAction.NewId()}/sessions",
                PrivateAccessPermissions.SessionsCreate,
                TenantRole.Viewer),
        };

    [Theory]
    [MemberData(nameof(Actions))]
    public Task Built_in_roles_receive_their_permissions(GuardedAction action) => AssertRoleMatrixAsync(action);
}
