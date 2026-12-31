// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceConnections.Domain;
using Pole.Workloads;

namespace Pole.Features.ResourceConnections.Application.Topology;

internal union ResolveConnectionSnapshotOutcome(
    ConnectionTargetSnapshot,
    ResourceConnectionSourceHasNoPlacements,
    ResourceConnectionDestinationHasNoPlacement,
    ResourceConnectionEndpointMissing,
    ResourceConnectionDestinationDeletingConflict);

/// <summary>Reads what a stored connection resolves to now, in the transaction that changes it.</summary>
internal sealed class ResourceConnectionSnapshots(
    ResourceConnectionPlacements placements,
    ResourceConnectionEndpointCatalog endpointCatalog
)
{
    public async Task<ResolveConnectionSnapshotOutcome> ResolveAsync(
        ResourceConnection connection,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var destinationType = ResourceTypeId.Create(connection.DestinationResourceTypeId);
        var endpointResult = await endpointCatalog.ResolveAsync(
            connection.TenantId,
            destinationType,
            connection.DestinationResourceId,
            connection.EndpointId,
            session,
            cancellationToken);
        return endpointResult switch
        {
            ResolvedConnectionEndpoint endpoint => await ResolvePlacementsAsync(
                connection,
                ResourceTypeId.Create(connection.SourceResourceTypeId),
                destinationType,
                endpoint,
                session,
                cancellationToken),
            ConnectionDestinationDeleting => new ResourceConnectionDestinationDeletingConflict(connection.Id),
            ConnectionEndpointMissing => new ResourceConnectionEndpointMissing(connection.Id),
            ConnectionEndpointUnsupportedByProvider => new ResourceConnectionEndpointMissing(connection.Id),
        };
    }

    private async Task<ResolveConnectionSnapshotOutcome> ResolvePlacementsAsync(
        ResourceConnection connection,
        ResourceTypeId sourceType,
        ResourceTypeId destinationType,
        ResolvedConnectionEndpoint endpoint,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        return await placements.ResolveAsync(
                connection.TenantId,
                (sourceType, connection.SourceResourceId),
                (destinationType, connection.DestinationResourceId),
                endpoint,
                session,
                cancellationToken) switch
            {
                ConnectionTargetSnapshot snapshot => snapshot,
                ConnectionSourceHasNoPlacements => new ResourceConnectionSourceHasNoPlacements(connection.Id),
                ConnectionDestinationHasNoPlacement => new ResourceConnectionDestinationHasNoPlacement(connection.Id),
            };
    }
}
