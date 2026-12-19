// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Frozen;

namespace Pole.Features.Core.Multitenancy;

public enum TenantRole
{
    Viewer = 0,
    Member = 1,
    Admin = 2,
    Owner = 3,
}

/// <summary>
///     The roles a membership holds in single resource groups, in addition to its tenant-wide role. Owner is a
///     tenant-wide role only.
/// </summary>
public sealed record ResourceGroupRoles
{
    public ResourceGroupRoles(IEnumerable<KeyValuePair<string, TenantRole>> roles)
    {
        ArgumentNullException.ThrowIfNull(roles);
        var entries = roles.ToArray();
        if (entries.Any(entry => string.IsNullOrWhiteSpace(entry.Key)))
            throw new ArgumentException("Resource group IDs must not be blank.", nameof(roles));
        if (entries.Any(entry => !IsAssignable(entry.Value)))
            throw new ArgumentException("A resource group role must be Viewer, Member or Admin.", nameof(roles));
        ByGroup = entries.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public static ResourceGroupRoles None { get; } = new([]);

    public IReadOnlyDictionary<string, TenantRole> ByGroup { get; }

    /// <summary>The roles that can be assigned in one resource group.</summary>
    public static bool IsAssignable(TenantRole role) =>
        role is TenantRole.Viewer or TenantRole.Member or TenantRole.Admin;

    /// <summary>The role assigned in this group, or null when none is.</summary>
    public TenantRole? In(string resourceGroupId) =>
        ByGroup.TryGetValue(resourceGroupId, out var role) ? role : null;

    public bool Equals(ResourceGroupRoles? other) => other is not null && ByGroup.Count == other.ByGroup.Count &&
        ByGroup.All(entry => other.In(entry.Key) == entry.Value);

    public override int GetHashCode() => ByGroup.Count;
}

/// <summary>
///     The caller's verified membership in the active tenant. Platform administration grants none.
///     <see cref="Role" /> is the tenant-wide role, or null for a member of selected resource groups only, who holds
///     no Tenant-scoped permission. <see cref="ResourceGroupRoles" /> adds to the tenant-wide role and never reduces it.
/// </summary>
public sealed record TenantContext(
    string TenantId,
    string TenantName,
    TenantRole? Role,
    ResourceGroupRoles ResourceGroupRoles
);

public interface ITenantContextAccessor
{
    TenantContext? Current { get; set; }
}

public sealed class TenantContextAccessor : ITenantContextAccessor
{
    public TenantContext? Current { get; set; }
}
