// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;

namespace Pole.Features.ResourceGroups.Contracts;

public sealed record AdmitResourceGroupsRequest(
    string TenantId,
    IReadOnlyCollection<string> ResourceGroupIds
);

public sealed record ResourceGroupsAdmitted;

/// <summary>Groups that are unknown, being deleted or owned by another tenant; the caller cannot tell which.</summary>
public sealed record ResourceGroupsUnavailable(
    IReadOnlyList<string> ResourceGroupIds
);

public union AdmitResourceGroupsOutcome(ResourceGroupsAdmitted, ResourceGroupsUnavailable);

/// <summary>
///     Confirms inside the caller's transaction that every group is an active group of the tenant, and fences each
///     one so that a concurrent deletion either sees the caller's writes or makes them fail.
/// </summary>
public delegate Task<AdmitResourceGroupsOutcome> AdmitResourceGroups(
    AdmitResourceGroupsRequest request,
    IClientSessionHandle session,
    CancellationToken cancellationToken = default);

/// <summary>The names of the tenant's active groups among the given IDs; other IDs are absent.</summary>
public delegate Task<IReadOnlyDictionary<string, string>> LoadResourceGroupNames(
    string tenantId,
    IReadOnlyCollection<string> resourceGroupIds,
    CancellationToken cancellationToken = default);
