// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceDeployments.Application;
using Pole.Tests.Integration.Infrastructure;
using Pole.Workloads;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

[Collection(IntegrationTestCollection.Tenant3)]
public sealed class ResourceDeploymentsRoleMatrixTests(
    MongoReplicaSetFixture fixture
) : RoleMatrixTestBase(fixture)
{
    public static TheoryData<GuardedAction> Actions =>
        new()
        {
            new GuardedAction(
                "read runtime logs",
                "GET",
                $"/api/v1/resource-deployments/{DeploymentPlaceholder}/runtime-logs" +
                "?instanceUid=pod-1&container=app&expectedRevision=1&tailLines=10",
                ResourceDeploymentsPermissions.LogsRead,
                TenantRole.Viewer),
        };

    private const string DeploymentPlaceholder = "{deployment}";

    [Theory]
    [MemberData(nameof(Actions))]
    public Task Built_in_roles_receive_their_permissions(GuardedAction action) => AssertRoleMatrixAsync(action);

    protected override async Task<GuardedAction> PrepareAsync(GuardedAction action)
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("role-matrix"));
        var deployment = await Fixture.DbContext.InsertResourceDeploymentAsync(
            Data.TenantId,
            ResourceTypeId.Create("pole/web-service"),
            GuardedAction.NewId(),
            group.Id);
        return action with
        {
            Route = action.Route.Replace(DeploymentPlaceholder, deployment.Id, StringComparison.Ordinal),
        };
    }
}
