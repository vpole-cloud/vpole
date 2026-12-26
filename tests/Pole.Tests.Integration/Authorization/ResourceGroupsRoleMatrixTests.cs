// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceGroups.Application;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

[Collection(IntegrationTestCollection.Tenant3)]
public sealed class ResourceGroupsRoleMatrixTests(
    MongoReplicaSetFixture fixture
) : RoleMatrixTestBase(fixture)
{
    public static TheoryData<GuardedAction> Actions =>
        new()
        {
            new GuardedAction(
                "list resource groups",
                "GET",
                "/api/v1/resource-groups?pageNumber=1&pageSize=10",
                ResourceGroupsPermissions.Read,
                TenantRole.Viewer),
            new GuardedAction(
                "delete resource group",
                "DELETE",
                $"/api/v1/resource-groups/{GroupPlaceholder}",
                ResourceGroupsPermissions.Delete,
                TenantRole.Admin),
            new GuardedAction(
                "delete isolation scope",
                "DELETE",
                $"/api/v1/resource-groups/{GroupPlaceholder}/isolation-scopes/{GuardedAction.NewId()}",
                ResourceGroupsPermissions.DeleteIsolationScope,
                TenantRole.Member),
        };

    private const string GroupPlaceholder = "{group}";

    [Theory]
    [MemberData(nameof(Actions))]
    public Task Built_in_roles_receive_their_permissions(GuardedAction action) => AssertRoleMatrixAsync(action);

    protected override async Task<GuardedAction> PrepareAsync(GuardedAction action)
    {
        if (!action.Route.Contains(GroupPlaceholder, StringComparison.Ordinal))
            return action;
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("role-matrix"));
        return action with { Route = action.Route.Replace(GroupPlaceholder, group.Id, StringComparison.Ordinal) };
    }
}
