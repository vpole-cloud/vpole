// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;

namespace Pole.Mediator;

/// <summary>
///     Stops a tenant-wide operation that requires platform administrator access.
/// </summary>
public sealed record TenantPlatformAdminRequired : IMediatorRejection;

/// <summary>The operation runs only for a signed-in user, and the scope acts for another actor.</summary>
public sealed record UserActorRequired : IMediatorRejection;

/// <summary>An automation actor sent a command for a resource or effect outside the authority it holds.</summary>
public sealed record AutomationCommandNotCovered : IMediatorRejection;

/// <summary>The caller's active-tenant role does not grant the permission the operation declares.</summary>
public sealed record TenantPermissionRequired(
    string Permission
) : IMediatorRejection;

/// <summary>An operation without exactly one access classification or a tenant operation without a permission.</summary>
public sealed record OperationAccessUndeclared(
    string Operation
) : IMediatorRejection;

/// <summary>A tenant-owned operation requires a resolved active tenant, including for admins.</summary>
public sealed record TenantContextRequired : IMediatorRejection;

/// <summary>The operation cannot use a tenant different from its resolved active selection.</summary>
public sealed record TenantContextMismatch : IMediatorRejection;

/// <summary>
///     The operation's target resource does not exist in the active tenant or is outside the caller's read scope.
///     It maps to the owning feature's own not-found problem.
/// </summary>
public sealed record TenantResourceNotFound(
    string ResourceId,
    ResourceNotFoundProblem Problem
) : IMediatorRejection;
