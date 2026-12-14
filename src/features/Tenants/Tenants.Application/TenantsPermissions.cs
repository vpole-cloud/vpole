// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;

namespace Pole.Features.Tenants.Application;

public static class TenantsPermissions
{
    public const string Namespace = "pole/tenants";
    public const string MembersRead = Namespace + ".members.read";
    public const string MembersManage = Namespace + ".members.manage";
    public const string OwnersManage = Namespace + ".owners.manage";

    public static TenantPermissionSet Set { get; } = new(
        Namespace,
        [
            new TenantPermission(MembersRead, TenantPermissionScope.Tenant, TenantRole.Viewer),
            new TenantPermission(MembersManage, TenantPermissionScope.Tenant, TenantRole.Admin),
            new TenantPermission(OwnersManage, TenantPermissionScope.Tenant, TenantRole.Owner),
        ]);
}
