// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Tenants.Domain;

namespace Pole.Features.Tenants.Application.Common;

public sealed record TenantDto(
    string Id,
    string Name,
    TenantRole? Role,
    bool IsDefault
);

/// <summary>Both fields are required in a request: an omitted role would otherwise be read as Viewer.</summary>
public sealed record TenantMemberGroupRoleDto(
    [property: JsonRequired]
    string ResourceGroupId,
    [property: JsonRequired]
    TenantRole Role
);

/// <summary>A null <see cref="Role" /> is a member of the listed resource groups only.</summary>
public sealed record TenantMemberDto(
    string Id,
    string TenantId,
    string UserId,
    string Email,
    TenantRole? Role,
    IReadOnlyList<TenantMemberGroupRoleDto> ResourceGroupRoles,
    bool IsDefault,
    long Revision
);

public static class TenantDtoExtensions
{
    public static TenantDto ToDto(
        this Tenant tenant,
        TenantRole? role,
        bool isDefault = false) => new(tenant.Id, tenant.Name, role, isDefault);

    public static TenantMemberDto ToDto(this TenantMember member) => new(
        member.Id,
        member.TenantId,
        member.UserId,
        member.Email,
        member.Role,
        member.ResourceGroupRoles.ToDtos(),
        member.IsDefault,
        member.Revision);

    public static TenantMemberGroupRoleDto[] ToDtos(this IEnumerable<TenantMemberGroupRole> roles) =>
        roles.Select(item => new TenantMemberGroupRoleDto(item.ResourceGroupId, item.Role)).ToArray();
}
