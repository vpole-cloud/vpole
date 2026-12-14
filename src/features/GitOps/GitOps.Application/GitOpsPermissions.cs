// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;

namespace Pole.Features.GitOps.Application;

public static class GitOpsPermissions
{
    public const string Namespace = "pole/gitops";

    /// <summary>Read repository sources, their runs, operations, inventories, previews and adoption candidates.</summary>
    public const string Read = Namespace + ".read";

    /// <summary>
    ///     Create, change, synchronize, retry, pause, resume and delete repository sources, and create or confirm
    ///     lifecycle previews. GitOps workers apply declarations with server authority, so managing a source
    ///     grants tenant-wide write power.
    /// </summary>
    public const string Manage = Namespace + ".manage";

    public static TenantPermissionSet Set { get; } = new(
        Namespace,
        [
            new TenantPermission(Read, TenantPermissionScope.Tenant, TenantRole.Viewer),
            new TenantPermission(Manage, TenantPermissionScope.Tenant, TenantRole.Admin),
        ]);
}
