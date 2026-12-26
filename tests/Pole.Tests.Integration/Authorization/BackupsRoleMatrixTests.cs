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
    public static TheoryData<GuardedAction> Actions =>
        new()
        {
            new GuardedAction(
                "restore backup",
                "POST",
                $"/api/v1/backups/archives/{ArchivePlaceholder}/restores",
                BackupsPermissions.Restore,
                TenantRole.Admin,
                new { idempotencyKey = "restore", name = "restored", backupId = "backup", confirmed = true }),
            new GuardedAction(
                "forget archive",
                "DELETE",
                $"/api/v1/backups/archives/{ArchivePlaceholder}?confirmed=true",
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
                $"/api/v1/backups/destinations/{DestinationPlaceholder}?expectedRevision=1",
                BackupsPermissions.Delete,
                TenantRole.Member),
            new GuardedAction(
                "list policies",
                "GET",
                "/api/v1/backups/policies",
                BackupsPermissions.Read,
                TenantRole.Viewer),
            new GuardedAction(
                "stop policy",
                "DELETE",
                $"/api/v1/backups/policies/{PolicyPlaceholder}?expectedRevision=999",
                BackupsPermissions.Delete,
                TenantRole.Member),
            new GuardedAction(
                "read operation",
                "GET",
                $"/api/v1/backups/operations/{OperationPlaceholder}",
                BackupsPermissions.Read,
                TenantRole.Viewer),
        };

    private const string DestinationPlaceholder = "{destination}";
    private const string PolicyPlaceholder = "{policy}";
    private const string ArchivePlaceholder = "{archive}";
    private const string OperationPlaceholder = "{operation}";

    [Theory]
    [MemberData(nameof(Actions))]
    public Task Built_in_roles_receive_their_permissions(GuardedAction action) => AssertRoleMatrixAsync(action);

    protected override async Task<GuardedAction> PrepareAsync(GuardedAction action)
    {
        if (!action.Route.Contains('{', StringComparison.Ordinal))
            return action;
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("role-matrix"));
        var destination = await Fixture.DbContext.InsertBackupDestinationAsync(Data.TenantId, group.Id, "role-matrix");
        var (policy, archive, operation) = await Fixture.Database.InsertBackupHistoryAsync(
            Data.TenantId,
            group.Id,
            "role-matrix",
            DateTime.UtcNow);
        return action with
        {
            Route = action.Route
                .Replace(DestinationPlaceholder, destination.Id, StringComparison.Ordinal)
                .Replace(PolicyPlaceholder, policy.Id, StringComparison.Ordinal)
                .Replace(ArchivePlaceholder, archive.Id, StringComparison.Ordinal)
                .Replace(OperationPlaceholder, operation.Id, StringComparison.Ordinal),
        };
    }
}
