// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;

namespace Pole.Features.ResourceGroups.Application;

/// <summary>Isolation scopes and runtime cells belong to their resource group.</summary>
public static class ResourceGroupsPermissions
{
    public const string Namespace = "pole/resource-groups";
    public const string Read = Namespace + ".read";

    /// <summary>Create or change resource groups and isolation scopes, and retry runtime cells.</summary>
    public const string Write = Namespace + ".write";

    /// <summary>Delete an isolation scope of a resource group.</summary>
    public const string DeleteIsolationScope = Namespace + ".isolation-scopes.delete";

    /// <summary>
    ///     Delete a resource group. Tenant-wide: it ends the roles assigned in the group, and the membership of
    ///     everyone who holds no other role, so a role in the group does not grant it.
    /// </summary>
    public const string Delete = Namespace + ".delete";

    public static TenantPermissionSet Set { get; } = new(
        Namespace,
        [
            new TenantPermission(Read, TenantPermissionScope.ResourceGroup, TenantRole.Viewer),
            new TenantPermission(Write, TenantPermissionScope.ResourceGroup, TenantRole.Member),
            new TenantPermission(DeleteIsolationScope, TenantPermissionScope.ResourceGroup, TenantRole.Member),
            new TenantPermission(Delete, TenantPermissionScope.Tenant, TenantRole.Admin),
        ]);
}
