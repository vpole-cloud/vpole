// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.SourceBuilds.Application;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

[Collection(IntegrationTestCollection.Tenant4)]
public sealed class SourceBuildsRoleMatrixTests(
    MongoReplicaSetFixture fixture
) : RoleMatrixTestBase(fixture)
{
    public static TheoryData<GuardedAction> Actions => new()
    {
        new GuardedAction(
            "read build logs",
            "GET",
            $"/api/v1/source-build-jobs/{GuardedAction.NewId()}/logs?webServiceId={GuardedAction.NewId()}",
            SourceBuildsPermissions.LogsRead,
            TenantRole.Viewer),
        new GuardedAction(
            "start build",
            "POST",
            $"/api/v1/source-build-configurations/{GuardedAction.NewId()}/builds",
            SourceBuildsPermissions.Write,
            TenantRole.Member),
        new GuardedAction(
            "delete build configuration",
            "DELETE",
            $"/api/v1/source-build-configurations/{GuardedAction.NewId()}",
            SourceBuildsPermissions.Delete,
            TenantRole.Member),
    };

    [Theory]
    [MemberData(nameof(Actions))]
    public Task Built_in_roles_receive_their_permissions(GuardedAction action) => AssertRoleMatrixAsync(action);
}
