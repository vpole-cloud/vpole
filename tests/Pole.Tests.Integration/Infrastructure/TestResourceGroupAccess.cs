// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pole.Features.Core.Multitenancy;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>
///     Test-only membership coverage, which production memberships cannot express until #141: a tenant can be
///     limited to selected resource groups, each with its own role, and a caller can be a member of selected groups
///     only, without a tenant-wide role. Unselected tenants keep the production behaviour of every group with the
///     tenant role.
/// </summary>
public sealed class TestResourceGroupAccess : IResourceGroupAccessResolver
{
    private readonly ConcurrentDictionary<string, ImmutableDictionary<string, TenantRole?>> selections =
        new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, bool> groupOnly = new(StringComparer.Ordinal);

    public ResourceGroupSelection ReadableGroups(TenantContext context) =>
        selections.TryGetValue(context.TenantId, out var groups)
            ? new SelectedResourceGroups(groups.Keys)
            : context.Role is null
                ? SelectedResourceGroups.None
                : AllResourceGroups.Instance;

    public TenantRole? RoleIn(TenantContext context, string resourceGroupId) =>
        !selections.TryGetValue(context.TenantId, out var groups)
            ? context.Role
            : groups.TryGetValue(resourceGroupId, out var role)
                ? role ?? context.Role
                : null;

    public ResourceGroupSelection ReadableGroupsWhere(TenantContext context, Func<TenantRole, bool> roleQualifies) =>
        selections.TryGetValue(context.TenantId, out var groups)
            ? new SelectedResourceGroups(groups
                .Where(group => (group.Value ?? context.Role) is { } role && roleQualifies(role))
                .Select(group => group.Key))
            : context.Role is { } tenantRole && roleQualifies(tenantRole)
                ? AllResourceGroups.Instance
                : SelectedResourceGroups.None;

    /// <summary>Covers exactly these groups with the tenant role.</summary>
    public void Select(string tenantId, params string[] resourceGroupIds)
    {
        groupOnly.TryRemove(tenantId, out _);
        selections[tenantId] = resourceGroupIds.ToImmutableDictionary(
            id => id,
            _ => (TenantRole?)null,
            StringComparer.Ordinal);
    }

    /// <summary>Covers exactly these groups, each with its own role; the caller keeps the tenant-wide role.</summary>
    public void Grant(string tenantId, IReadOnlyDictionary<string, TenantRole> roles)
    {
        groupOnly.TryRemove(tenantId, out _);
        selections[tenantId] = roles.ToImmutableDictionary(
            pair => pair.Key,
            pair => (TenantRole?)pair.Value,
            StringComparer.Ordinal);
    }

    /// <summary>
    ///     A member of these groups only, each with its own role, and without a tenant-wide role (#141): the resolved
    ///     <see cref="TenantContext.Role" /> is null, so every Tenant-scoped permission is refused.
    /// </summary>
    public void GrantGroupOnly(string tenantId, IReadOnlyDictionary<string, TenantRole> roles)
    {
        Grant(tenantId, roles);
        groupOnly[tenantId] = true;
    }

    public void Reset(string tenantId)
    {
        selections.TryRemove(tenantId, out _);
        groupOnly.TryRemove(tenantId, out _);
    }

    /// <summary>
    ///     Replaces the production resolver, and the tenant context accessor with one that drops the tenant-wide role
    ///     of a group-only membership when the production middleware resolves the caller's membership.
    /// </summary>
    public void ReplaceIn(IServiceCollection services)
    {
        services.Replace(ServiceDescriptor.Singleton<IResourceGroupAccessResolver>(this));
        services.Replace(ServiceDescriptor.Scoped<ITenantContextAccessor>(_ => new GroupOnlyContextAccessor(this)));
    }

    private sealed class GroupOnlyContextAccessor(
        TestResourceGroupAccess access
    ) : ITenantContextAccessor
    {
        private TenantContext? current;

        public TenantContext? Current
        {
            get => current;
            set => current = value is not null && access.groupOnly.ContainsKey(value.TenantId)
                ? value with { Role = null }
                : value;
        }
    }
}
