// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Tenants.Domain;

namespace Pole.Features.Tenants.Application.Members;

public sealed record TenantMemberActor(
    string Subject,
    bool PlatformAdmin
)
{
    public static TenantMemberActor From(string subject, IReadOnlyCollection<string>? roles) =>
        new(subject, roles?.Contains(Roles.Admin) == true);

    public bool CanManage(
        Tenant tenant,
        TenantMember target,
        TenantRole? nextRole)
    {
        // TODO(#134): remove the platform-administrator bypass with the recovery operation.
        if (PlatformAdmin)
            return true;
        var current = tenant.Members.FirstOrDefault(member => member.UserId == Subject);
        var permissions = TenantsPermissions.Set;
        return current is not null && permissions.Grants(current.Role, TenantsPermissions.MembersManage) &&
            ((target.Role != TenantRole.Owner && nextRole != TenantRole.Owner) ||
                permissions.Grants(current.Role, TenantsPermissions.OwnersManage));
    }
}

public sealed record TenantMemberManagementForbidden;
