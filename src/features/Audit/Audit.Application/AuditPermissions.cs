// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;

namespace Pole.Features.Audit.Application;

public static class AuditPermissions
{
    public const string Namespace = "pole/audit";

    /// <summary>The tenant's complete audit history.</summary>
    public const string TenantRead = Namespace + ".tenant.read";

    /// <summary>A resource's Activity timeline.</summary>
    public const string ResourceRead = Namespace + ".resource.read";

    /// <summary>
    ///     Records with <c>Administrators</c> visibility and the request context (client address, user agent,
    ///     session and network attributes) of every record a read returns.
    /// </summary>
    public const string AdministratorRecordsRead = Namespace + ".administrator-records.read";

    public static TenantPermissionSet Set { get; } = new(
        Namespace,
        [
            new TenantPermission(TenantRead, TenantPermissionScope.Tenant, TenantRole.Admin),
            new TenantPermission(ResourceRead, TenantPermissionScope.ResourceGroup, TenantRole.Viewer),
            new TenantPermission(AdministratorRecordsRead, TenantPermissionScope.Tenant, TenantRole.Admin),
        ]);
}
