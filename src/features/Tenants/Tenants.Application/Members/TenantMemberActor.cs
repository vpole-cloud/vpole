// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.Tenants.Domain;

namespace Pole.Features.Tenants.Application.Members;

/// <summary>
///     The user managing a member. Authority comes only from their live membership; the platform administrator
///     role grants none.
/// </summary>
public sealed record TenantMemberActor(
    string Subject
)
{
    public bool CanManage(
        Tenant tenant,
        TenantMember target,
        TenantRole? nextRole)
    {
        var current = tenant.Members.FirstOrDefault(member => member.UserId == Subject);
        var permissions = TenantsPermissions.Set;
        return current is not null && permissions.Grants(current.Role, TenantsPermissions.MembersManage) &&
            ((target.Role != TenantRole.Owner && nextRole != TenantRole.Owner) ||
                permissions.Grants(current.Role, TenantsPermissions.OwnersManage));
    }
}

public sealed record TenantMemberManagementForbidden;
