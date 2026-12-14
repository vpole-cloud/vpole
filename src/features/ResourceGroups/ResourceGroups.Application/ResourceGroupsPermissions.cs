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

    /// <summary>Delete a resource group or an isolation scope.</summary>
    public const string Delete = Namespace + ".delete";

    public static TenantPermissionSet Set { get; } = new(
        Namespace,
        [
            new TenantPermission(Read, TenantPermissionScope.ResourceGroup, TenantRole.Viewer),
            new TenantPermission(Write, TenantPermissionScope.ResourceGroup, TenantRole.Member),
            new TenantPermission(Delete, TenantPermissionScope.ResourceGroup, TenantRole.Member),
        ]);
}
