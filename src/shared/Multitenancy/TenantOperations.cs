// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Frozen;

namespace Pole.Features.Core.Multitenancy;

public static class TenantHeaders
{
    public const string TenantId = "X-Pole-Tenant-ID";
}

// Every API operation declares exactly one access classification below. OperationAccess finds it, the
// endpoint convention rejects a missing or ambiguous one at startup and the Mediator rejects it at runtime.

/// <summary>
///     Runs in the caller's active tenant and requires the permission declared with
///     <see cref="RequiresTenantPermissionAttribute" />.
/// </summary>
public interface ITenantOperation
{
    string? TenantId { get; }
}

/// <summary>Requires the platform administrator role. It never grants tenant access.</summary>
public interface IPlatformOperation;

/// <summary>An administrator operates on the route tenant without a tenant header.</summary>
public interface IPlatformTenantOperation : IPlatformOperation
{
    string TenantId { get; }
}

/// <summary>An authenticated user acts only on their own identity, memberships or sessions.</summary>
public interface ISelfServiceOperation;

/// <summary>An anonymous operation that verifies a capability carried by the request itself.</summary>
public interface IPublicOperation;

/// <summary>
///     Authenticates its own narrow credential, such as a deployment token. A signed-in user calling the
///     same operation is authorized by the handler through tenant permissions.
/// </summary>
public interface ICredentialOperation;

/// <summary>Manages the members of the route tenant. Its permissions are evaluated against live membership.</summary>
public interface ITenantMemberOperation
{
    string TenantId { get; }
}

public interface ITenantMemberReadOperation : ITenantMemberOperation;

public interface ITenantMemberManageOperation : ITenantMemberOperation;

public interface ITenantMemberRoleOperation : ITenantMemberManageOperation
{
    TenantRole Role { get; }
}

public interface ITenantMemberTargetOperation : ITenantMemberManageOperation
{
    string MemberId { get; }
}

public enum OperationAccessKind
{
    Tenant,
    TenantMember,
    Platform,
    SelfService,
    Public,
    Credential,
}

public static class OperationAccess
{
    /// <summary>The classifications an operation type declares; a valid operation declares exactly one.</summary>
    public static IReadOnlyList<OperationAccessKind> Of(Type operationType)
    {
        var kinds = new List<OperationAccessKind>(1);
        Add<ITenantOperation>(OperationAccessKind.Tenant);
        Add<ITenantMemberOperation>(OperationAccessKind.TenantMember);
        Add<IPlatformOperation>(OperationAccessKind.Platform);
        Add<ISelfServiceOperation>(OperationAccessKind.SelfService);
        Add<IPublicOperation>(OperationAccessKind.Public);
        Add<ICredentialOperation>(OperationAccessKind.Credential);
        return kinds;

        void Add<TMarker>(OperationAccessKind kind)
        {
            if (typeof(TMarker).IsAssignableFrom(operationType))
                kinds.Add(kind);
        }
    }

    /// <summary>
    ///     Feature assemblies whose resource-group-scoped operations do not declare a target yet. Their operations
    ///     keep the tenant-level permission check. Entries are removed as #137 (remaining group-owned resources),
    ///     #138 (search) and #139 (connections, builds, backups, domains and tenant-wide views) migrate them; the
    ///     list only shrinks.
    /// </summary>
    public static IReadOnlySet<string> ResourceGroupTargetsPending { get; } = new[]
    {
        "Pole.Features.Audit.Application",
        "Pole.Features.Backups.Application",
        "Pole.Features.Functions.Application",
        "Pole.Features.Postgres.Application",
        "Pole.Features.PrivateAccess.Application",
        "Pole.Features.RedisServices.Application",
        "Pole.Features.ResourceConnections.Application",
        "Pole.Features.ResourceDeployments.Application",
        "Pole.Features.ResourceGroups.Application",
        "Pole.Features.SeaweedFS.Application",
        "Pole.Features.Secrets.Application",
        "Pole.Features.SourceBuilds.Application",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Whether an operation may require a resource-group permission without declaring its target.</summary>
    public static bool IsResourceGroupTargetPending(Type operationType) =>
        operationType.Assembly.GetName().Name is { } name && ResourceGroupTargetsPending.Contains(name);

    /// <summary>
    ///     Null when the operation is valid; otherwise why its access declaration is invalid. Without a catalog the
    ///     permission checks are skipped; without locators, the check that a declared resource has one.
    /// </summary>
    public static string? Validate(
        Type operationType,
        TenantPermissionCatalog? catalog,
        ResourceGroupLocators? locators = null)
    {
        var kinds = Of(operationType);
        if (kinds.Count != 1)
            return kinds.Count == 0
                ? $"Operation '{operationType.FullName}' declares no access classification."
                : $"Operation '{operationType.FullName}' declares several access classifications: {string.Join(", ", kinds)}.";

        var permission = TenantPermissionDeclarations.Of(operationType);
        if (kinds[0] == OperationAccessKind.Tenant && permission is null)
            return $"Tenant operation '{operationType.FullName}' declares no required permission.";

        if (permission is not null && kinds[0] != OperationAccessKind.Tenant)
            return $"Operation '{operationType.FullName}' is not a tenant operation but declares permission '{permission}'.";

        if (permission is not null && catalog is not null && !catalog.Contains(permission))
            return $"Operation '{operationType.FullName}' requires undeclared permission '{permission}'.";

        return ValidateResourceGroupTarget(operationType, permission, catalog, locators);
    }

    private static string? ValidateResourceGroupTarget(
        Type operationType,
        string? permission,
        TenantPermissionCatalog? catalog,
        ResourceGroupLocators? locators)
    {
        var declarations = ResourceGroupDeclarations.Of(operationType);
        if (declarations.Count > 1)
            return $"Operation '{operationType.FullName}' declares several resource-group targets.";

        var additional = ResourceGroupDeclarations.DeclaresAdditionalTargets(operationType);
        if (additional && declarations.Count == 0)
            return $"Operation '{operationType.FullName}' declares additional resource targets without a primary " +
                $"resource-group target.";

        if (typeof(ITenantStoredTargetsOperation).IsAssignableFrom(operationType) && locators is not null &&
            !locators.ResolvesStoredTargets(operationType))
            return $"Operation '{operationType.FullName}' declares stored resource targets, but no stored-target " +
                $"resolver is registered.";

        if (permission is null || catalog is null)
            return null;

        var groupScoped = catalog.ScopeOf(permission) == TenantPermissionScope.ResourceGroup;
        if (declarations.Count == 1 && !groupScoped)
            return $"Operation '{operationType.FullName}' declares a resource-group target, but permission " +
                $"'{permission}' is tenant-scoped.";

        if (declarations.Count == 0)
            return groupScoped && !IsResourceGroupTargetPending(operationType)
                ? $"Operation '{operationType.FullName}' requires resource-group permission '{permission}' but " +
                $"declares no resource-group target."
                : null;

        return declarations[0] is { Kind: ResourceGroupDeclarationKind.Resource, ResourceType: { } resource } &&
            locators is not null && !locators.Contains(resource)
                ? $"Operation '{operationType.FullName}' targets resource '{resource.FullName}', which has no " +
                $"registered resource-group locator."
                : null;
    }
}
