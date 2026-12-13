// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;

namespace Pole.Features.Domains.Application;

/// <summary>
///     Domain zones are tenant-wide. Hostname bindings are changed through their workload's own operations
///     and permissions.
/// </summary>
public static class DomainsPermissions
{
    public const string Namespace = "pole/domains";

    /// <summary>Read domain zones and the hostname reservations within them.</summary>
    public const string Read = Namespace + ".read";

    public const string Write = Namespace + ".write";
    public const string Delete = Namespace + ".delete";

    public static TenantPermissionSet Set { get; } = new(
        Namespace,
        [
            new TenantPermission(Read, TenantPermissionScope.Tenant, TenantRole.Viewer),
            new TenantPermission(Write, TenantPermissionScope.Tenant, TenantRole.Member),
            new TenantPermission(Delete, TenantPermissionScope.Tenant, TenantRole.Member),
        ]);
}
