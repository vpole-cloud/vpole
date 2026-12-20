// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using Pole.Features.Core.Multitenancy;

namespace Pole.Features.Tenants.Domain;

public sealed record Tenant(
    [property: BsonId]
    [property: BsonRepresentation(BsonType.ObjectId)]
    string Id,
    string Name,
    DateTime CreatedAtUtc,
    ImmutableList<TenantMember> Members,
    long ReferenceFence
);

/// <summary>A role in one resource group. Owner is a tenant-wide role only.</summary>
/// <summary>
///     A membership holds at least one role: <see cref="Role" /> in the whole tenant, or null, and
///     <see cref="ResourceGroupRoles" /> in single groups, which add to the tenant-wide role.
/// </summary>
public sealed record TenantMember(
    [property: BsonId]
    [property: BsonRepresentation(BsonType.ObjectId)]
    string Id,
    string TenantId,
    string UserId,
    string Email,
    TenantRole? Role,
    ImmutableList<TenantMemberGroupRole> ResourceGroupRoles,
    DateTime CreatedAtUtc,
    bool IsDefault,
    long Revision
)
{
    public TenantRoleAssignment Assignment() => new(Role, ResourceGroupRoles);
}

public static class TenantFactory
{
    public static Tenant Create(string name, string? id = null) => new(
        Id: id ?? ObjectId.GenerateNewId().ToString(),
        Name: name,
        CreatedAtUtc: DateTime.UtcNow,
        Members: [],
        ReferenceFence: 0);

    public static TenantMember CreateMember(
        string tenantId,
        string userId,
        string email,
        TenantRole role,
        bool isDefault = false) => CreateMember(tenantId, userId, email, TenantRoleAssignment.TenantWide(role), isDefault);

    public static TenantMember CreateMember(
        string tenantId,
        string userId,
        string email,
        TenantRoleAssignment roles,
        bool isDefault = false) => new(
        Id: ObjectId.GenerateNewId().ToString(),
        TenantId: tenantId,
        UserId: userId,
        Email: email,
        Role: roles.Role,
        ResourceGroupRoles: roles.ResourceGroupRoles,
        CreatedAtUtc: DateTime.UtcNow,
        IsDefault: isDefault,
        Revision: 1);
}
