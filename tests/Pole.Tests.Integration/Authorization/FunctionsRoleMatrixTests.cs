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
    public static TheoryData<GuardedAction> Actions => new()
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
            $"/api/v1/function-apps/{GuardedAction.NewId()}/invocations?take=10",
            FunctionsPermissions.LogsRead,
            TenantRole.Viewer),
        new GuardedAction(
            "delete function app",
            "DELETE",
            $"/api/v1/function-apps/{GuardedAction.NewId()}",
            FunctionsPermissions.Delete,
            TenantRole.Member),
    };

    [Theory]
    [MemberData(nameof(Actions))]
    public Task Built_in_roles_receive_their_permissions(GuardedAction action) => AssertRoleMatrixAsync(action);
}
