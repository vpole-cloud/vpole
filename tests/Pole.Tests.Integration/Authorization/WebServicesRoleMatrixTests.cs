// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.WebServices.Application;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

[Collection(IntegrationTestCollection.Tenant1)]
public sealed class WebServicesRoleMatrixTests(
    MongoReplicaSetFixture fixture
) : RoleMatrixTestBase(fixture)
{
    public static TheoryData<GuardedAction> Actions =>
        new()
        {
            new GuardedAction(
                "create deployment token",
                "POST",
                $"/api/v1/web-services/{ServicePlaceholder}/deployment-tokens",
                WebServicesPermissions.DeploymentTokensManage,
                TenantRole.Admin,
                new { name = "ci" }),
            new GuardedAction(
                "revoke deployment token",
                "DELETE",
                $"/api/v1/web-services/{ServicePlaceholder}/deployment-tokens/{GuardedAction.NewId()}",
                WebServicesPermissions.DeploymentTokensManage,
                TenantRole.Admin),
            new GuardedAction(
                "delete web service",
                "DELETE",
                $"/api/v1/web-services/{ServicePlaceholder}",
                WebServicesPermissions.Delete,
                TenantRole.Member),
        };

    private const string ServicePlaceholder = "{service}";

    [Theory]
    [MemberData(nameof(Actions))]
    public Task Built_in_roles_receive_their_permissions(GuardedAction action) => AssertRoleMatrixAsync(action);

    protected override async Task<GuardedAction> PrepareAsync(GuardedAction action)
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("role-matrix"));
        var service = await Fixture.DbContext.InsertWebServiceAsync(
            Data.SeedWebService(group.Id, Data.TenantId, "role-matrix", GuardedAction.NewId()));
        return action with { Route = action.Route.Replace(ServicePlaceholder, service.Id, StringComparison.Ordinal) };
    }
}
