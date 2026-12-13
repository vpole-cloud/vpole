// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.SeaweedFS.Application;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

[Collection(IntegrationTestCollection.Tenant2)]
public sealed class SeaweedFSRoleMatrixTests(
    MongoReplicaSetFixture fixture
) : RoleMatrixTestBase(fixture)
{
    public static TheoryData<GuardedAction> Actions => new()
    {
        new GuardedAction(
            "reveal service administrator credentials",
            "GET",
            $"/api/v1/seaweedfs/{GuardedAction.NewId()}/credentials",
            SeaweedFSPermissions.CredentialsRead,
            TenantRole.Admin),
        new GuardedAction(
            "reveal bucket credentials",
            "GET",
            $"/api/v1/seaweedfs/{GuardedAction.NewId()}/buckets/{GuardedAction.NewId()}/credentials",
            SeaweedFSPermissions.CredentialsRead,
            TenantRole.Admin),
        new GuardedAction(
            "rotate bucket credentials",
            "POST",
            $"/api/v1/seaweedfs/{GuardedAction.NewId()}/buckets/{GuardedAction.NewId()}/rotate-credentials",
            SeaweedFSPermissions.CredentialsRotate,
            TenantRole.Admin,
            new { expectedRevision = 1 }),
        new GuardedAction(
            "list services",
            "GET",
            "/api/v1/seaweedfs?pageNumber=1&pageSize=10",
            SeaweedFSPermissions.Read,
            TenantRole.Viewer),
        new GuardedAction(
            "delete service",
            "DELETE",
            $"/api/v1/seaweedfs/{GuardedAction.NewId()}?expectedRevision=1",
            SeaweedFSPermissions.Delete,
            TenantRole.Member),
    };

    [Theory]
    [MemberData(nameof(Actions))]
    public Task Built_in_roles_receive_their_permissions(GuardedAction action) => AssertRoleMatrixAsync(action);
}
