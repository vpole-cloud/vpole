// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.Tenants.Domain;

namespace Pole.Features.Tenants.Application.Members;

internal static class TenantMemberAccess
{
    /// <summary>The context that the request pipeline evaluates for this live membership.</summary>
    public static TenantContext ToContext(this TenantMember member, Tenant tenant) => new(
        tenant.Id,
        tenant.Name,
        member.Role,
        new ResourceGroupRoles(
            member.ResourceGroupRoles.Select(item => KeyValuePair.Create(item.ResourceGroupId, item.Role))));
}
