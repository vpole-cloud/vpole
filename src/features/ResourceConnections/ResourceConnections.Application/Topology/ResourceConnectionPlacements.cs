// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Workloads;

namespace Pole.Features.ResourceConnections.Application.Topology;

internal union ResolveConnectionPlacementsOutcome(
    ConnectionTargetSnapshot,
    ConnectionSourceHasNoPlacements,
    ConnectionDestinationTargetMissing);

/// <summary>Resolves the one placement of each end, for a new connection and for a changed placement or endpoint.</summary>
internal sealed class ResourceConnectionPlacements(
    LoadResourceDeploymentConnectionPlacements loadPlacements
)
{
    public async Task<ResolveConnectionPlacementsOutcome> ResolveAsync(
        string tenantId,
        (ResourceTypeId Type, string Id) source,
        (ResourceTypeId Type, string Id) destination,
        ResolvedConnectionEndpoint endpoint,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (await LoadCurrentAsync(tenantId, source, session, cancellationToken) is not { } from)
            return new ConnectionSourceHasNoPlacements();
        var to = await LoadCurrentAsync(tenantId, destination, session, cancellationToken);
        if (to is null || ResourceConnectionTopology.Evaluate(from.DeploymentTargetId, to.DeploymentTargetId) !=
            ConnectionTopologyKind.Eligible)
            return new ConnectionDestinationTargetMissing(from.DeploymentTargetId);

        return ConnectionTargetSnapshot.Create(
            to.DeploymentTargetId,
            to.DeploymentId,
            to.RuntimeCellId,
            to.KubernetesNamespace,
            endpoint.ServiceName,
            endpoint.ServicePort.Value,
            endpoint.TargetPort.Value,
            new ConnectionSourcePlacement(from.DeploymentId, from.RuntimeCellId, from.KubernetesNamespace));
    }

    /// <summary>
    ///     The placement that is not being deleted. A resource that can be connected never has two, so a second one throws
    ///     instead of opening access for one of them.
    /// </summary>
    public async Task<ResourceDeploymentConnectionPlacement?> LoadCurrentAsync(
        string tenantId,
        (ResourceTypeId Type, string Id) resource,
        IClientSessionHandle session,
        CancellationToken cancellationToken) =>
        (await loadPlacements(
            new LoadResourceDeploymentConnectionPlacementsRequest(tenantId, resource.Type, resource.Id),
            session,
            cancellationToken)).SingleOrDefault(item => !item.DeletionRequested);
}
