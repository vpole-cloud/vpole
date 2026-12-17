// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Frozen;

namespace Pole.Features.Core.Multitenancy;

/// <summary>Every resource group of the tenant, including groups created later.</summary>
public sealed record AllResourceGroups
{
    public static AllResourceGroups Instance { get; } = new();

    private AllResourceGroups()
    {
    }
}

/// <summary>Exactly these resource groups. An empty selection matches no group; it never means "all".</summary>
public sealed record SelectedResourceGroups
{
    public SelectedResourceGroups(IEnumerable<string> resourceGroupIds)
    {
        ArgumentNullException.ThrowIfNull(resourceGroupIds);
        var ids = resourceGroupIds.ToArray();
        if (ids.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Resource group IDs must not be blank.", nameof(resourceGroupIds));
        Ids = ids.ToFrozenSet(StringComparer.Ordinal);
    }

    public static SelectedResourceGroups None { get; } = new([]);

    public IReadOnlySet<string> Ids { get; }

    public bool Equals(SelectedResourceGroups? other) => other is not null && Ids.SetEquals(other.Ids);

    public override int GetHashCode() => Ids.Count;
}

/// <summary>Which resource groups a scope covers. Each case is explicit; there is no implicit "unfiltered".</summary>
public union ResourceGroupSelection(AllResourceGroups, SelectedResourceGroups);

/// <summary>
///     The resource groups whose resources a caller may read in one tenant. User-facing queries of group-owned
///     documents filter by this scope; worker and reconciliation queries never take one.
/// </summary>
public sealed record TenantReadScope
{
    private TenantReadScope(string tenantId, ResourceGroupSelection groups)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        TenantId = tenantId;
        Groups = groups;
    }

    public string TenantId { get; }

    public ResourceGroupSelection Groups { get; }

    public static TenantReadScope AllGroups(string tenantId) => new(tenantId, AllResourceGroups.Instance);

    public static TenantReadScope SelectedGroups(string tenantId, IEnumerable<string> resourceGroupIds) => new(
        tenantId,
        new SelectedResourceGroups(resourceGroupIds));

    public static TenantReadScope Of(string tenantId, ResourceGroupSelection groups) => new(tenantId, groups);

    /// <summary>True when the scope matches no group at all.</summary>
    public bool IsEmpty => Groups is SelectedResourceGroups { Ids.Count: 0 };

    public bool Includes(string resourceGroupId) => Groups switch
    {
        AllResourceGroups => true,
        SelectedResourceGroups selected => selected.Ids.Contains(resourceGroupId),
    };

    /// <summary>
    ///     Intersects the scope with a group the caller asked for. Narrowing never widens the scope: a group
    ///     outside it yields an empty selection. A blank request keeps the scope unchanged.
    /// </summary>
    public TenantReadScope Narrow(string? requestedResourceGroupId)
    {
        if (string.IsNullOrWhiteSpace(requestedResourceGroupId))
            return this;

        return new TenantReadScope(
            TenantId,
            Includes(requestedResourceGroupId)
                ? new SelectedResourceGroups([requestedResourceGroupId])
                : SelectedResourceGroups.None);
    }
}

/// <summary>
///     Resolves what the caller's verified membership covers in resource groups. Until resource-group memberships
///     exist (#141), a tenant membership covers every group with its tenant role.
/// </summary>
public interface IResourceGroupAccessResolver
{
    /// <summary>The groups whose resources the caller may see.</summary>
    ResourceGroupSelection ReadableGroups(TenantContext context);

    /// <summary>The caller's role in one group, or null when the membership does not cover it.</summary>
    TenantRole? RoleIn(TenantContext context, string resourceGroupId);

    /// <summary>
    ///     The readable groups in which the caller's role satisfies <paramref name="roleQualifies" />. Every group
    ///     stays <see cref="AllResourceGroups" /> only when one role covers them all and qualifies.
    /// </summary>
    ResourceGroupSelection ReadableGroupsWhere(TenantContext context, Func<TenantRole, bool> roleQualifies);
}

/// <summary>
///     Every group with the tenant-wide role. A membership without a tenant-wide role covers no group here; group-only
///     memberships get their own resolver with #141.
/// </summary>
public sealed class TenantWideResourceGroupAccessResolver : IResourceGroupAccessResolver
{
    public ResourceGroupSelection ReadableGroups(TenantContext context) =>
        context.Role is null ? SelectedResourceGroups.None : AllResourceGroups.Instance;

    public TenantRole? RoleIn(TenantContext context, string resourceGroupId) => context.Role;

    public ResourceGroupSelection ReadableGroupsWhere(TenantContext context, Func<TenantRole, bool> roleQualifies) =>
        context.Role is { } role && roleQualifies(role) ? AllResourceGroups.Instance : SelectedResourceGroups.None;
}
