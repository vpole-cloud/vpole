// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.Tenants.Contracts;

namespace Pole.Features.PrivateAccess.Application;

public static class PrivateAccessPermissions
{
    public const string Namespace = "pole/private-access";

    /// <summary>The caller's own grants and their metadata, in each grant's resource group.</summary>
    public const string GrantsRead = Namespace + ".grants.read";

    /// <summary>Issue a session ticket for one of the caller's own grants, in the grant's resource group.</summary>
    public const string SessionsCreate = Namespace + ".sessions.create";

    /// <summary>
    ///     Create, revoke and list every grant of the tenant. Tenant-wide: managing grants is administration of the
    ///     tenant's members, so a group role does not grant it.
    /// </summary>
    public const string GrantsManage = Namespace + ".grants.manage";

    public static TenantPermissionSet Set { get; } = new(
        Namespace,
        [
            new TenantPermission(GrantsRead, TenantPermissionScope.ResourceGroup, TenantRole.Viewer),
            new TenantPermission(SessionsCreate, TenantPermissionScope.ResourceGroup, TenantRole.Viewer),
            new TenantPermission(GrantsManage, TenantPermissionScope.Tenant, TenantRole.Admin),
        ]);

    /// <summary>For fences and row rules that re-check the live membership instead of the request's context.</summary>
    internal static bool Grants(TenantMemberSnapshot member, string permissionId) =>
        Set.Grants(
            member.Role switch
            {
                TenantMembershipRole.Viewer => TenantRole.Viewer,
                TenantMembershipRole.Member => TenantRole.Member,
                TenantMembershipRole.Admin => TenantRole.Admin,
                TenantMembershipRole.Owner => TenantRole.Owner,
                _ => throw new ArgumentOutOfRangeException(nameof(member), member.Role, "Unknown tenant role."),
            },
            permissionId);
}
