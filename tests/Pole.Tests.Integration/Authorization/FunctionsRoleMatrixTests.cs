// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.Functions.Application;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

[Collection(IntegrationTestCollection.Tenant4)]
public sealed class FunctionsRoleMatrixTests(
    MongoReplicaSetFixture fixture
) : RoleMatrixTestBase(fixture)
{
    public static TheoryData<GuardedAction> Actions =>
        new()
        {
            new GuardedAction(
                "list function apps",
                "GET",
                "/api/v1/function-apps?pageNumber=1&pageSize=10",
                FunctionsPermissions.Read,
                TenantRole.Viewer),
            new GuardedAction(
                "read invocations",
                "GET",
                $"/api/v1/function-apps/{AppPlaceholder}/invocations?take=10",
                FunctionsPermissions.LogsRead,
                TenantRole.Viewer),
            new GuardedAction(
                "read function app deletion",
                "GET",
                $"/api/v1/function-apps/{AppName}/deletion",
                FunctionsPermissions.Delete,
                TenantRole.Member),
            new GuardedAction(
                "delete function app",
                "DELETE",
                $"/api/v1/function-apps/{AppName}",
                FunctionsPermissions.Delete,
                TenantRole.Member),
        };

    private const string AppPlaceholder = "{app}";
    private const string AppName = "role-matrix";

    [Theory]
    [MemberData(nameof(Actions))]
    public Task Built_in_roles_receive_their_permissions(GuardedAction action) => AssertRoleMatrixAsync(action);

    protected override async Task<GuardedAction> PrepareAsync(GuardedAction action)
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("role-matrix"));
        var app = await Fixture.Database.InsertPreparedFunctionAppAsync(Data.TenantId, group.Id, AppName);
        return action with { Route = action.Route.Replace(AppPlaceholder, app.Id, StringComparison.Ordinal) };
    }
}
