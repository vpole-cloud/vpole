// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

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

// Transitional markers: removed once every operation declares a permission.
public interface ITenantReadOperation : ITenantOperation;

public interface ITenantWriteOperation : ITenantOperation;

public interface ITenantCreateOperation : ITenantWriteOperation;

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

    /// <summary>Null when the operation is valid; otherwise why its access declaration is invalid.</summary>
    public static string? Validate(Type operationType, TenantPermissionCatalog? catalog)
    {
        var kinds = Of(operationType);
        if (kinds.Count != 1)
            return kinds.Count == 0
                ? $"Operation '{operationType.FullName}' declares no access classification."
                : $"Operation '{operationType.FullName}' declares several access classifications: {string.Join(", ", kinds)}.";

        var permission = TenantPermissionDeclarations.Of(operationType);
        if (kinds[0] == OperationAccessKind.Tenant && permission is null &&
            !typeof(ITenantReadOperation).IsAssignableFrom(operationType) &&
            !typeof(ITenantWriteOperation).IsAssignableFrom(operationType))
            return $"Tenant operation '{operationType.FullName}' declares no required permission.";

        if (permission is not null && kinds[0] is not (OperationAccessKind.Tenant or OperationAccessKind.Credential))
            return $"Operation '{operationType.FullName}' is not a tenant operation but declares permission '{permission}'.";

        if (permission is not null && catalog is not null && !catalog.Contains(permission))
            return $"Operation '{operationType.FullName}' requires undeclared permission '{permission}'.";

        return null;
    }
}
