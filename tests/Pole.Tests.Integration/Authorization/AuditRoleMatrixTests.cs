// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Audit.Application;
using Pole.Features.Core.Multitenancy;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

[Collection(IntegrationTestCollection.Tenant4)]
public sealed class AuditRoleMatrixTests(
    MongoReplicaSetFixture fixture
) : RoleMatrixTestBase(fixture)
{
    public static TheoryData<GuardedAction> Actions =>
        new()
        {
            new GuardedAction(
                "read tenant history",
                "GET",
                "/api/v1/audit-records",
                AuditPermissions.TenantRead,
                TenantRole.Admin),
            new GuardedAction(
                "read resource timeline",
                "GET",
                $"/api/v1/audit-records/resource?resourceType=pole%2Fweb-service&resourceId={GuardedAction.NewId()}",
                AuditPermissions.ResourceRead,
                TenantRole.Viewer),
        };

    [Theory]
    [MemberData(nameof(Actions))]
    public Task Built_in_roles_receive_their_permissions(GuardedAction action) => AssertRoleMatrixAsync(action);
}
