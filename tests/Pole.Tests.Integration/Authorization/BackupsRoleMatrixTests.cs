// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Backups.Application;
using Pole.Features.Core.Multitenancy;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

[Collection(IntegrationTestCollection.Tenant2)]
public sealed class BackupsRoleMatrixTests(
    MongoReplicaSetFixture fixture
) : RoleMatrixTestBase(fixture)
{
    public static TheoryData<GuardedAction> Actions => new()
    {
        new GuardedAction(
            "restore backup",
            "POST",
            $"/api/v1/backups/archives/{GuardedAction.NewId()}/restores",
            BackupsPermissions.Restore,
            TenantRole.Admin,
            new { idempotencyKey = "restore", name = "restored", backupId = "backup", confirmed = true }),
        new GuardedAction(
            "forget archive",
            "DELETE",
            $"/api/v1/backups/archives/{GuardedAction.NewId()}?confirmed=true",
            BackupsPermissions.ArchivesForget,
            TenantRole.Admin),
        new GuardedAction(
            "list destinations",
            "GET",
            "/api/v1/backups/destinations",
            BackupsPermissions.Read,
            TenantRole.Viewer),
        new GuardedAction(
            "delete destination",
            "DELETE",
            $"/api/v1/backups/destinations/{GuardedAction.NewId()}?expectedRevision=1",
            BackupsPermissions.Delete,
            TenantRole.Member),
    };

    [Theory]
    [MemberData(nameof(Actions))]
    public Task Built_in_roles_receive_their_permissions(GuardedAction action) => AssertRoleMatrixAsync(action);
}
