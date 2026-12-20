// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using Pole.Features.Core.Multitenancy;

namespace Pole.Features.Tenants.Domain;

/// <summary>A role in one resource group. Owner is a tenant-wide role only.</summary>
public sealed record TenantMemberGroupRole(
    [property: BsonRepresentation(BsonType.ObjectId)]
    string ResourceGroupId,
    TenantRole Role
);

/// <summary>
///     The roles a membership or an invitation holds: a tenant-wide role, roles in single resource groups, or both.
/// </summary>
public sealed record TenantRoleAssignment(
    TenantRole? Role,
    ImmutableList<TenantMemberGroupRole> ResourceGroupRoles
)
{
    public const int MaximumResourceGroupRoles = 100;

    public static TenantRoleAssignment TenantWide(TenantRole role) => new(role, []);

    /// <summary>Assigned roles in a canonical order; a caller validates its input before, so a violation throws.</summary>
    public static TenantRoleAssignment Create(TenantRole? role, IEnumerable<TenantMemberGroupRole> resourceGroupRoles)
    {
        ImmutableList<TenantMemberGroupRole> roles =
        [
            .. resourceGroupRoles
                .Select(item => item with { ResourceGroupId = ObjectId.Parse(item.ResourceGroupId).ToString() })
                .OrderBy(item => item.ResourceGroupId, StringComparer.Ordinal),
        ];
        if (role is null && roles.IsEmpty)
            throw new ArgumentException("At least one role is required.", nameof(resourceGroupRoles));
        if (roles.Count > MaximumResourceGroupRoles)
            throw new ArgumentException("Too many resource group roles.", nameof(resourceGroupRoles));
        if (roles.Any(item => item.Role == TenantRole.Owner))
            throw new ArgumentException("Owner is a tenant-wide role only.", nameof(resourceGroupRoles));
        if (roles.DistinctBy(item => item.ResourceGroupId).Count() != roles.Count)
            throw new ArgumentException("A resource group has one role.", nameof(resourceGroupRoles));
        return new TenantRoleAssignment(role, roles);
    }

    public string[] GroupIds() => ResourceGroupRoles.Select(item => item.ResourceGroupId).ToArray();

    public bool IsSameAs(TenantRoleAssignment other) => Role == other.Role &&
        ResourceGroupRoles.ToHashSet().SetEquals(other.ResourceGroupRoles);
}
