// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Application;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

[Collection(IntegrationTestCollection.Tenant2)]
public sealed class GitOpsRoleMatrixTests(
    MongoReplicaSetFixture fixture
) : RoleMatrixTestBase(fixture)
{
    private const string Root = "/api/v1/gitops/sources";

    public static TheoryData<GuardedAction> Actions =>
        new()
        {
            new GuardedAction(
                "read repository source",
                "GET",
                $"{Root}/{GuardedAction.NewId()}",
                GitOpsPermissions.Read,
                TenantRole.Viewer),
            new GuardedAction(
                "create repository source",
                "POST",
                $"{Root}/",
                GitOpsPermissions.Manage,
                TenantRole.Admin,
                new
                {
                    idempotencyKey = Guid.NewGuid(),
                    provider = "github",
                    connectionId = GuardedAction.NewId(),
                    externalRepositoryId = "1",
                    branch = "main",
                    manifestDirectory = "",
                }),
            new GuardedAction(
                "update repository source",
                "PUT",
                $"{Root}/{GuardedAction.NewId()}",
                GitOpsPermissions.Manage,
                TenantRole.Admin,
                new { expectedRevision = 1, pollIntervalSeconds = 300 }),
            new GuardedAction(
                "sync repository source",
                "POST",
                $"{Root}/{GuardedAction.NewId()}/sync",
                GitOpsPermissions.Manage,
                TenantRole.Admin,
                new { expectedRevision = 1, idempotencyKey = Guid.NewGuid() }),
            new GuardedAction(
                "retry repository run",
                "POST",
                $"{Root}/{GuardedAction.NewId()}/retry",
                GitOpsPermissions.Manage,
                TenantRole.Admin,
                new { expectedRevision = 1, idempotencyKey = Guid.NewGuid(), runId = GuardedAction.NewId() }),
            new GuardedAction(
                "pause repository source",
                "POST",
                $"{Root}/{GuardedAction.NewId()}/pause",
                GitOpsPermissions.Manage,
                TenantRole.Admin,
                new { expectedRevision = 1 }),
            new GuardedAction(
                "resume repository source",
                "POST",
                $"{Root}/{GuardedAction.NewId()}/resume",
                GitOpsPermissions.Manage,
                TenantRole.Admin,
                new { expectedRevision = 1 }),
            new GuardedAction(
                "delete repository source",
                "DELETE",
                $"{Root}/{GuardedAction.NewId()}?expectedRevision=1",
                GitOpsPermissions.Manage,
                TenantRole.Admin),
            new GuardedAction(
                "create lifecycle preview",
                "POST",
                $"{Root}/{GuardedAction.NewId()}/previews",
                GitOpsPermissions.Manage,
                TenantRole.Admin,
                new { intent = "Detach", expectedRevision = 1 }),
            new GuardedAction(
                "confirm lifecycle preview",
                "POST",
                $"{Root}/{GuardedAction.NewId()}/previews/{GuardedAction.NewId()}/confirm",
                GitOpsPermissions.Manage,
                TenantRole.Admin,
                new { expectedRevision = 1 }),
        };

    [Theory]
    [MemberData(nameof(Actions))]
    public Task Built_in_roles_receive_their_permissions(GuardedAction action) => AssertRoleMatrixAsync(action);
}
