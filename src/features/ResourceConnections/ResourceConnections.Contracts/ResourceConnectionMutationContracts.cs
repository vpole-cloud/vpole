// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Workloads;

namespace Pole.Features.ResourceConnections.Contracts;

public sealed record ResourceConnectionTopologyValid(
    int RefreshedCount
);

public sealed record ResourceConnectionSourceHasNoPlacements(
    string ConnectionId
);

public sealed record ResourceConnectionDestinationHasNoPlacement(
    string ConnectionId
);

public sealed record ResourceConnectionEndpointMissing(
    string ConnectionId
);

public sealed record ResourceConnectionDestinationDeletingConflict(
    string ConnectionId
);

public sealed record ResourceConnectionConcurrentMutation(
    string ConnectionId
);

public union ReconcileConnectionsForResourceOutcome(
    ResourceConnectionTopologyValid,
    ResourceConnectionSourceHasNoPlacements,
    ResourceConnectionDestinationHasNoPlacement,
    ResourceConnectionEndpointMissing,
    ResourceConnectionDestinationDeletingConflict,
    ResourceConnectionConcurrentMutation);

/// <summary>
///     Caller has already acquired the resource registration write fence and made
///     its tentative mutation in this transaction. A conflict aborts the caller's
///     whole transaction, including the tentative placement or endpoint change.
/// </summary>
public delegate Task<ReconcileConnectionsForResourceOutcome> ReconcileConnectionsForResource(
    ReconcileConnectionsForResourceRequest request,
    IClientSessionHandle session,
    CancellationToken cancellationToken = default);

public sealed record ResourceConnectionsCascaded(
    int Count
);

public sealed record ResourceConnectionCascadeConflict(
    string ConnectionId
);

public union CascadeConnectionsForResourceDeletionOutcome(
    ResourceConnectionsCascaded,
    ResourceConnectionCascadeConflict);

public static class CascadeConnectionsForResourceDeletionOutcomeExtensions
{
    public static TResult Match<TResult>(
        this CascadeConnectionsForResourceDeletionOutcome outcome,
        Func<ResourceConnectionsCascaded, TResult> cascaded,
        Func<ResourceConnectionCascadeConflict, TResult> conflict) => outcome switch
    {
        ResourceConnectionsCascaded success => cascaded(success),
        ResourceConnectionCascadeConflict error => conflict(error),
    };
}

/// <summary>
///     Closes the connections of a deleted resource, using their retained cleanup snapshots. They are deleted, or
///     suspended when the resource can be restored. A suspended connection is deleted by a later call without a date.
/// </summary>
public delegate Task<CascadeConnectionsForResourceDeletionOutcome> CascadeConnectionsForResourceDeletion(
    CascadeConnectionsForResourceDeletionRequest request,
    IClientSessionHandle session,
    CancellationToken cancellationToken = default);

public sealed record ReconcileConnectionsForResourceRequest(
    string TenantId,
    ResourceTypeId ResourceType,
    string ResourceId
);

public sealed record CascadeConnectionsForResourceDeletionRequest(
    string TenantId,
    ResourceTypeId ResourceType,
    string ResourceId,
    IReadOnlyList<ResourceConnectionPlanningVersion>? ReviewedConnections = null,
    DateTime? RestorableUntilUtc = null
);

/// <summary>
///     Connections that did not come back with their resource, because the endpoint that they used no longer exists. Of
///     those that the caller may not read, only the number is known.
/// </summary>
public sealed record LostResourceConnections(
    IReadOnlyList<ResourceDeletionConnection> Visible,
    int HiddenCount
);

public union RestoreConnectionsForResourceOutcome(LostResourceConnections, ResourceConnectionCascadeConflict);

/// <summary>
///     Opens the suspended connections of a resource that the current user restores. Call it in the transaction of the
///     restore, after the resource and its placement are stored. A connection whose other end is deleted too stays
///     suspended. A lost connection is deleted with its own audit record.
/// </summary>
public delegate Task<RestoreConnectionsForResourceOutcome> RestoreConnectionsForResource(
    RestoreConnectionsForResourceRequest request,
    IClientSessionHandle session,
    CancellationToken cancellationToken);

public sealed record RestoreConnectionsForResourceRequest(
    string TenantId,
    ResourceTypeId ResourceType,
    string ResourceId
);

public sealed record LoadResourceConnectionCascadePlanningRequest(
    string TenantId,
    ResourceTypeId ResourceType,
    string ResourceId
);

public delegate Task<IReadOnlyList<ResourceConnectionPlanningVersion>> LoadResourceConnectionCascadePlanning(
    LoadResourceConnectionCascadePlanningRequest request,
    IClientSessionHandle session,
    CancellationToken cancellationToken);
