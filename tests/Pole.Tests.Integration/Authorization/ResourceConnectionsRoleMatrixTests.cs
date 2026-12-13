// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceConnections.Application;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

[Collection(IntegrationTestCollection.Tenant3)]
public sealed class ResourceConnectionsRoleMatrixTests(
    MongoReplicaSetFixture fixture
) : RoleMatrixTestBase(fixture)
{
    public static TheoryData<GuardedAction> Actions => new()
    {
        new GuardedAction(
            "read resource connection",
            "GET",
            $"/api/v1/resource-connections/{GuardedAction.NewId()}",
            ResourceConnectionsPermissions.Read,
            TenantRole.Viewer),
        new GuardedAction(
            "delete resource connection",
            "DELETE",
            $"/api/v1/resource-connections/{GuardedAction.NewId()}",
            ResourceConnectionsPermissions.Delete,
            TenantRole.Member),
    };

    [Theory]
    [MemberData(nameof(Actions))]
    public Task Built_in_roles_receive_their_permissions(GuardedAction action) => AssertRoleMatrixAsync(action);
}
