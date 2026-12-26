// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Actors;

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

/// <summary>
///     A command that changes one resource named the way a manifest names it. An automation actor, such as a GitOps
///     operation, may send only these commands, and only for the resource and effect its authority covers. The marker
///     does not authorize a user: a resource-group permission still needs its own declared target.
/// </summary>
public interface ITenantResourceCommand : ITenantOperation
{
    string ResourceKind { get; }

    string ResourceName { get; }

    ResourceCommandEffect Effect { get; }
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
    /// <summary>The tenant-wide role to assign, or null when the operation assigns roles in single groups only.</summary>
    TenantRole? Role { get; }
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
            return
                $"Operation '{operationType.FullName}' is not a tenant operation but declares permission '{permission}'.";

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
                $"'{permission}' is not resource-group-scoped.";

        if (declarations.Count == 0)
            return groupScoped
                ? $"Operation '{operationType.FullName}' requires resource-group permission '{permission}' but " +
                $"declares no resource-group target."
                : null;

        if (locators is null)
            return null;

        return declarations[0] switch
        {
            { Kind: ResourceGroupDeclarationKind.Resource, ResourceType: { } resource } when
                !locators.Contains(resource) =>
                $"Operation '{operationType.FullName}' targets resource '{resource.FullName}', which has no " +
                $"registered resource-group locator.",
            { Kind: ResourceGroupDeclarationKind.ResourceByName, ResourceType: { } resource } when
                locators.Find(resource) is not { FindsByName: true } =>
                $"Operation '{operationType.FullName}' names a resource '{resource.FullName}', which has no " +
                $"registered locator by name.",
            { Kind: ResourceGroupDeclarationKind.ResourceGroupByName } when locators.ResourceGroup is not
                    { FindsByName: true } =>
                $"Operation '{operationType.FullName}' names a resource group, but no locator finds groups by name.",
            _ => null,
        };
    }
}
