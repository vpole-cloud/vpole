// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Domain;

namespace Pole.Features.ResourceConnections.Application.Topology;

internal sealed record ResolvedResourceConnectionTopology(
    ConnectionTargetSnapshot Target
);

internal union ReadResourceConnectionTopologyOutcome(
    ResolvedResourceConnectionTopology,
    ConnectionResourceMissing,
    ConnectionEndpointUnsupported,
    ConnectionSourceHasNoPlacements,
    ConnectionPlacementDeleting,
    ConnectionDestinationHasNoPlacement);

internal sealed class ResourceConnectionTopologyAdmission(
    ResourceConnectionPlacements placements,
    ResourceConnectionEndpointCatalog endpoints
)
{
    public async Task<ReadResourceConnectionTopologyOutcome> ReadAsync(
        ResourceConnectionDefinition definition,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var published = await endpoints.ResolveAsync(
            definition.TenantId,
            definition.DestinationResourceType,
            definition.DestinationResourceId,
            definition.EndpointId,
            session,
            cancellationToken);
        return published switch
        {
            ResolvedConnectionEndpoint endpoint => await ResolveTargetAsync(endpoint),
            ConnectionEndpointMissing => new ConnectionResourceMissing(),
            ConnectionDestinationDeleting => new ConnectionPlacementDeleting(),
            ConnectionEndpointUnsupportedByProvider => new ConnectionEndpointUnsupported(),
        };

        async Task<ReadResourceConnectionTopologyOutcome> ResolveTargetAsync(ResolvedConnectionEndpoint endpoint) =>
            await placements.ResolveAsync(
                    definition.TenantId,
                    (definition.SourceResourceType, definition.SourceResourceId),
                    (definition.DestinationResourceType, definition.DestinationResourceId),
                    endpoint,
                    session,
                    cancellationToken) switch
                {
                    ConnectionTargetSnapshot target => await endpoints.IsDeletedAsync(
                        definition.TenantId,
                        definition.SourceResourceType,
                        definition.SourceResourceId,
                        session,
                        cancellationToken)
                        ? new ConnectionPlacementDeleting()
                        : new ResolvedResourceConnectionTopology(target),
                    ConnectionSourceHasNoPlacements error => error,
                    ConnectionDestinationHasNoPlacement error => error,
                };
    }
}
