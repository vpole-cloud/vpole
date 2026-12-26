// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Reflection;
using System.Text.RegularExpressions;

namespace Pole.Features.Core.Multitenancy;

/// <summary>
///     Where a permission can be granted. Operations that require a resource-group permission declare their
///     target (see <see cref="ResourceGroupDeclarations" />).
/// </summary>
public enum TenantPermissionScope
{
    /// <summary>Granted by the tenant-wide role only.</summary>
    Tenant,

    /// <summary>Granted by the tenant-wide role in every group, or by a role in one group there.</summary>
    ResourceGroup,

    /// <summary>
    ///     Granted by any membership, also one of selected resource groups only. For platform catalogs every member
    ///     needs, and for operations that answer only from the caller's own subject or read scope.
    /// </summary>
    AnyMember,
}

/// <summary>
///     A stable, feature-owned permission. <paramref name="DefaultRole" /> is the lowest built-in role that
///     receives it; the built-in roles are the permission sets derived from these values.
/// </summary>
public sealed record TenantPermission(
    string Id,
    TenantPermissionScope Scope,
    TenantRole DefaultRole
)
{
    public bool IsGrantedTo(TenantRole role) => role >= DefaultRole;
}

/// <summary>The permissions one owner declares in its namespace, such as <c>pole/postgres</c>.</summary>
public sealed record TenantPermissionSet(
    string Namespace,
    IReadOnlyList<TenantPermission> Permissions
)
{
    /// <summary>
    ///     For an owner's transactional fences that re-check a live tenant-wide role. Gives the same answer as the
    ///     catalog; a membership without a tenant-wide role is granted nothing.
    /// </summary>
    public bool Grants(TenantRole? role, string permissionId) => role is { } held &&
        Permissions.Any(permission => permission.Id == permissionId && permission.IsGrantedTo(held));
}

/// <summary>Declares the permission a tenant operation requires in its active tenant.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class RequiresTenantPermissionAttribute(
    string permissionId
) : Attribute
{
    public string PermissionId { get; } = permissionId;
}

public static class TenantPermissionDeclarations
{
    private static readonly ConcurrentDictionary<Type, string?> Cache = new();

    /// <summary>The permission declared by an operation type, or null when it declares none.</summary>
    public static string? Of(Type operationType) => Cache.GetOrAdd(
        operationType,
        static type => type.GetCustomAttribute<RequiresTenantPermissionAttribute>(false)?.PermissionId);
}

/// <summary>The validated permissions of every feature and the built-in role sets derived from them.</summary>
public sealed partial class TenantPermissionCatalog
{
    private readonly FrozenDictionary<string, TenantPermission> permissions;
    private readonly FrozenDictionary<TenantRole, FrozenSet<string>> roles;

    public TenantPermissionCatalog(IEnumerable<TenantPermissionSet> sets)
    {
        var errors = new List<string>();
        var namespaces = new HashSet<string>(StringComparer.Ordinal);
        var declared = new Dictionary<string, TenantPermission>(StringComparer.Ordinal);

        foreach (var set in sets)
        {
            if (!NamespacePattern().IsMatch(set.Namespace))
                errors.Add($"Permission namespace '{set.Namespace}' must look like 'owner/feature'.");
            else if (!namespaces.Add(set.Namespace))
                errors.Add($"Permission namespace '{set.Namespace}' is declared by more than one owner.");

            if (set.Permissions.Count == 0)
                errors.Add($"Permission namespace '{set.Namespace}' declares no permissions.");

            foreach (var permission in set.Permissions)
            {
                if (!PermissionPattern().IsMatch(permission.Id))
                    errors.Add($"Permission '{permission.Id}' must look like 'owner/feature.action'.");
                else if (!permission.Id.StartsWith(set.Namespace + ".", StringComparison.Ordinal))
                    errors.Add($"Permission '{permission.Id}' is outside its owner's namespace '{set.Namespace}'.");

                if (!Enum.IsDefined(permission.Scope))
                    errors.Add($"Permission '{permission.Id}' has an unknown scope.");
                if (!Enum.IsDefined(permission.DefaultRole))
                    errors.Add($"Permission '{permission.Id}' has an unknown default role.");
                else if (permission is { Scope: TenantPermissionScope.AnyMember, DefaultRole: not TenantRole.Viewer })
                    errors.Add(
                        $"Permission '{permission.Id}' belongs to any member, so its default role must be Viewer.");

                if (!declared.TryAdd(permission.Id, permission))
                    errors.Add($"Permission '{permission.Id}' is declared more than once.");
            }
        }

        if (errors.Count > 0)
            throw new InvalidOperationException(
                "The tenant permission catalog is invalid:" + Environment.NewLine + string.Join(
                    Environment.NewLine,
                    errors));

        permissions = declared.ToFrozenDictionary(StringComparer.Ordinal);
        roles = Enum.GetValues<TenantRole>()
            .ToFrozenDictionary(
                role => role,
                role => permissions.Values
                    .Where(permission => permission.IsGrantedTo(role))
                    .Select(permission => permission.Id)
                    .ToFrozenSet(StringComparer.Ordinal));
    }

    public IReadOnlyCollection<TenantPermission> Permissions => permissions.Values;

    public bool Contains(string permissionId) => permissions.ContainsKey(permissionId);

    /// <summary>The declared scope of a permission, or null for an undeclared permission.</summary>
    public TenantPermissionScope? ScopeOf(string permissionId) =>
        permissions.TryGetValue(permissionId, out var permission) ? permission.Scope : null;

    /// <summary>Unknown permissions are granted to no role.</summary>
    public bool Grants(TenantRole role, string permissionId) =>
        roles.TryGetValue(role, out var granted) && granted.Contains(permissionId);

    public IReadOnlySet<string> PermissionsOf(TenantRole role) =>
        roles.TryGetValue(role, out var granted) ? granted : FrozenSet<string>.Empty;

    [GeneratedRegex("^[a-z][a-z0-9-]*/[a-z][a-z0-9-]*$")]
    private static partial Regex NamespacePattern();

    [GeneratedRegex("^[a-z][a-z0-9-]*/[a-z][a-z0-9-]*(\\.[a-z][a-z0-9-]*)+$")]
    private static partial Regex PermissionPattern();
}

/// <summary>Answers permission questions for the caller's resolved active tenant.</summary>
public interface ITenantPermissionEvaluator
{
    /// <summary>
    ///     The resource groups the caller may read in the active tenant. Requires a resolved active tenant,
    ///     which the Mediator guarantees for every tenant operation.
    /// </summary>
    TenantReadScope ReadScope { get; }

    /// <summary>
    ///     Whether the caller's tenant-wide role grants the permission; any membership grants one declared with
    ///     <see cref="TenantPermissionScope.AnyMember" />. False without a resolved active tenant, for another
    ///     permission without a tenant-wide role, and for an undeclared permission.
    /// </summary>
    bool Has(string permissionId);

    /// <summary>
    ///     Whether the caller holds the permission in one resource group: for an action on a stored resource,
    ///     its persisted group; for a creation, the requested group. False outside the caller's groups and for a
    ///     permission that is not declared with <see cref="TenantPermissionScope.ResourceGroup" />.
    /// </summary>
    bool Has(string permissionId, string resourceGroupId);

    /// <summary>
    ///     The readable groups whose role grants a resource-group permission: what a list guarded by that
    ///     permission may show. Empty for a tenant-scoped or undeclared permission. Requires a resolved active
    ///     tenant.
    /// </summary>
    TenantReadScope ReadScopeFor(string permissionId);

    /// <summary>The scope for the permission <paramref name="operation" /> declares.</summary>
    TenantReadScope ReadScopeFor(ITenantReadScopedOperation operation);
}

public sealed class TenantPermissionEvaluator(
    ITenantContextAccessor tenantContextAccessor,
    TenantPermissionCatalog catalog,
    IResourceGroupAccessResolver resourceGroups
) : ITenantPermissionEvaluator
{
    public TenantReadScope ReadScope =>
        tenantContextAccessor.Current is { } context
            ? TenantReadScope.Of(context.TenantId, resourceGroups.ReadableGroups(context))
            : throw new InvalidOperationException("A read scope requires a resolved active tenant.");

    public bool Has(string permissionId) => tenantContextAccessor.Current is { } context &&
        (catalog.ScopeOf(permissionId) == TenantPermissionScope.AnyMember ||
            (context.Role is { } role && catalog.Grants(role, permissionId)));

    public bool Has(string permissionId, string resourceGroupId) => !string.IsNullOrWhiteSpace(resourceGroupId) &&
        catalog.ScopeOf(permissionId) == TenantPermissionScope.ResourceGroup &&
        tenantContextAccessor.Current is { } context && resourceGroups.RoleIn(context, resourceGroupId) is { } role &&
        catalog.Grants(role, permissionId);

    public TenantReadScope ReadScopeFor(string permissionId)
    {
        var context = tenantContextAccessor.Current ??
            throw new InvalidOperationException("A read scope requires a resolved active tenant.");
        return catalog.ScopeOf(permissionId) == TenantPermissionScope.ResourceGroup
            ? TenantReadScope.Of(
                context.TenantId,
                resourceGroups.ReadableGroupsWhere(context, role => catalog.Grants(role, permissionId)))
            : TenantReadScope.Of(context.TenantId, SelectedResourceGroups.None);
    }

    public TenantReadScope ReadScopeFor(ITenantReadScopedOperation operation) => ReadScopeFor(
        TenantPermissionDeclarations.Of(operation.GetType()) ?? throw new InvalidOperationException(
            $"Operation '{operation.GetType().FullName}' declares no required permission."));
}

/// <summary>
///     Evaluates a verified membership outside an HTTP request, such as a realtime subscription or delivery. It uses the
///     same catalog and <see cref="IResourceGroupAccessResolver" /> as the request pipeline, so both answer alike. The
///     caller loads the membership itself, at the moment of the decision; the evaluator never caches it.
/// </summary>
public sealed class TenantPermissionEvaluatorFactory(
    TenantPermissionCatalog catalog,
    IResourceGroupAccessResolver resourceGroups
)
{
    public ITenantPermissionEvaluator For(TenantContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new TenantPermissionEvaluator(
            new TenantContextAccessor
            {
                Current = context,
            },
            catalog,
            resourceGroups);
    }
}
