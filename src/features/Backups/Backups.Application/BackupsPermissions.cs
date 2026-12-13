// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;

namespace Pole.Features.Backups.Application;

public static class BackupsPermissions
{
    public const string Namespace = "pole/backups";

    /// <summary>Destinations, policies, archives, catalogs and operation history.</summary>
    public const string Read = Namespace + ".read";

    /// <summary>Create or change destinations and policies, and request a manual backup.</summary>
    public const string Write = Namespace + ".write";

    /// <summary>Delete a destination or stop a policy.</summary>
    public const string Delete = Namespace + ".delete";

    /// <summary>Restore a copy into a new resource.</summary>
    public const string Restore = Namespace + ".restore";

    /// <summary>Forget a retired archive and release its credential placement.</summary>
    public const string ArchivesForget = Namespace + ".archives.forget";

    public static TenantPermissionSet Set { get; } = new(
        Namespace,
        [
            new TenantPermission(Read, TenantPermissionScope.ResourceGroup, TenantRole.Viewer),
            new TenantPermission(Write, TenantPermissionScope.ResourceGroup, TenantRole.Member),
            new TenantPermission(Delete, TenantPermissionScope.ResourceGroup, TenantRole.Member),
            new TenantPermission(Restore, TenantPermissionScope.ResourceGroup, TenantRole.Admin),
            new TenantPermission(ArchivesForget, TenantPermissionScope.ResourceGroup, TenantRole.Admin),
        ]);
}
