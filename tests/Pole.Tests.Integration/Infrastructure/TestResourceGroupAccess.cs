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
///     limited to selected resource groups, each with its own role. Unselected tenants keep the production
///     behaviour of every group with the tenant role.
/// </summary>
public sealed class TestResourceGroupAccess : IResourceGroupAccessResolver
{
    private readonly ConcurrentDictionary<string, ImmutableDictionary<string, TenantRole?>> selections =
        new(StringComparer.Ordinal);

    public ResourceGroupSelection ReadableGroups(TenantContext context) =>
        selections.TryGetValue(context.TenantId, out var groups)
            ? new SelectedResourceGroups(groups.Keys)
            : AllResourceGroups.Instance;

    public TenantRole? RoleIn(TenantContext context, string resourceGroupId) =>
        !selections.TryGetValue(context.TenantId, out var groups)
            ? context.Role
            : groups.TryGetValue(resourceGroupId, out var role)
                ? role ?? context.Role
                : null;

    public ResourceGroupSelection ReadableGroupsWhere(TenantContext context, Func<TenantRole, bool> roleQualifies) =>
        selections.TryGetValue(context.TenantId, out var groups)
            ? new SelectedResourceGroups(groups.Where(group => roleQualifies(group.Value ?? context.Role))
                .Select(group => group.Key))
            : roleQualifies(context.Role)
                ? AllResourceGroups.Instance
                : SelectedResourceGroups.None;

    /// <summary>Covers exactly these groups with the tenant role.</summary>
    public void Select(string tenantId, params string[] resourceGroupIds) => selections[tenantId] =
        resourceGroupIds.ToImmutableDictionary(id => id, _ => (TenantRole?)null, StringComparer.Ordinal);

    /// <summary>Covers exactly these groups, each with its own role.</summary>
    public void Grant(string tenantId, IReadOnlyDictionary<string, TenantRole> roles) => selections[tenantId] =
        roles.ToImmutableDictionary(pair => pair.Key, pair => (TenantRole?)pair.Value, StringComparer.Ordinal);

    public void Reset(string tenantId) => selections.TryRemove(tenantId, out _);

    public void ReplaceIn(IServiceCollection services) =>
        services.Replace(ServiceDescriptor.Singleton<IResourceGroupAccessResolver>(this));
}
