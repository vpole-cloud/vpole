// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.Domains.Application;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

[Collection(IntegrationTestCollection.Tenant4)]
public sealed class DomainsRoleMatrixTests(
    MongoReplicaSetFixture fixture
) : RoleMatrixTestBase(fixture)
{
    public static TheoryData<GuardedAction> Actions =>
        new()
        {
            new GuardedAction(
                "list domain zones",
                "GET",
                "/api/v1/domain-zones",
                DomainsPermissions.Read,
                TenantRole.Viewer),
            new GuardedAction(
                "read the addresses of a domain zone",
                "GET",
                $"/api/v1/domain-zones/{GuardedAction.NewId()}/bindings",
                DomainsPermissions.Read,
                TenantRole.Viewer),
            new GuardedAction(
                "read domain zone",
                "GET",
                $"/api/v1/domain-zones/{GuardedAction.NewId()}",
                DomainsPermissions.Read,
                TenantRole.Viewer),
            new GuardedAction(
                "delete domain zone",
                "DELETE",
                $"/api/v1/domain-zones/{GuardedAction.NewId()}",
                DomainsPermissions.Delete,
                TenantRole.Member),
        };

    [Theory]
    [MemberData(nameof(Actions))]
    public Task Built_in_roles_receive_their_permissions(GuardedAction action) => AssertRoleMatrixAsync(action);
}
