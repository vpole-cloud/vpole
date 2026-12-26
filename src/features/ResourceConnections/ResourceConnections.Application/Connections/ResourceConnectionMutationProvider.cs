// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Events.Abstractions;
using Pole.Features.Outbox.Contracts;
using Pole.Features.ResourceConnections.Application.Mongo;
using Pole.Features.ResourceConnections.Application.Topology;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceConnections.Events;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Workloads;

namespace Pole.Features.ResourceConnections.Application.Connections;

internal union ResolveConnectionSnapshotOutcome(
    ConnectionTargetSnapshot,
    ResourceConnectionSourceHasNoPlacements,
    ResourceConnectionDestinationHasNoPlacement,
    ResourceConnectionEndpointMissing,
    ResourceConnectionDestinationDeletingConflict);

internal union RefreshConnectionOutcome(ResourceConnectionTopologyValid, ResourceConnectionConcurrentMutation);

internal sealed class MongoResourceConnectionMutationProvider(
    IMongoCollection<ResourceConnection> connections,
    ResourceConnectionPlacements placements,
    ResourceConnectionEndpointCatalog endpointCatalog,
    LoadResourceRegistrationPlanningSnapshot loadRegistration,
    FenceResourceRegistrationPlanningSnapshot fenceRegistration,
    StoreOutboxWrites storeOutboxWrites,
    TimeProvider timeProvider
)
{
    public async Task<ReconcileConnectionsForResourceOutcome> ReconcileAsync(
        ReconcileConnectionsForResourceRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default)
    {
        RequireTransaction(session);
        var affected = await connections.Find(
                session,
                ResourceConnectionFilters.ByResource(request.TenantId, request.ResourceType, request.ResourceId))
            .SortBy(item => item.Id)
            .ToListAsync(cancellationToken);
        var refreshedCount = 0;
        var outbox = new List<OutboxWrite>();
        foreach (var current in affected)
        {
            if (current.Lifecycle is not ActiveResourceConnection active)
                continue;
            var resolved = await ResolveSnapshotAsync(current, session, cancellationToken);
            ReconcileConnectionsForResourceOutcome resolution = resolved switch
            {
                ConnectionTargetSnapshot snapshot => await RefreshAsync(
                        current,
                        active,
                        snapshot,
                        session,
                        outbox,
                        cancellationToken) switch
                    {
                        ResourceConnectionTopologyValid refreshed => refreshed,
                        ResourceConnectionConcurrentMutation error => error,
                    },
                ResourceConnectionSourceHasNoPlacements error => error,
                ResourceConnectionDestinationHasNoPlacement error => error,
                ResourceConnectionEndpointMissing error => error,
                ResourceConnectionDestinationDeletingConflict error => error,
            };
            if (resolution is ResourceConnectionTopologyValid valid)
            {
                refreshedCount += valid.RefreshedCount;
                continue;
            }

            return resolution;
        }

        if (outbox.Count > 0)
            await storeOutboxWrites(session, outbox, cancellationToken);
        return new ResourceConnectionTopologyValid(refreshedCount);
    }

    private async Task<RefreshConnectionOutcome> RefreshAsync(
        ResourceConnection current,
        ActiveResourceConnection active,
        ConnectionTargetSnapshot snapshot,
        IClientSessionHandle session,
        List<OutboxWrite> outbox,
        CancellationToken cancellationToken)
    {
        // A refresh raises the generation, which is the ETag of the connection.
        if (active.Target.Snapshot == snapshot)
            return new ResourceConnectionTopologyValid(0);

        var updated = current.RefreshResolvedTarget(snapshot);
        var result = await connections.ReplaceOneAsync(
            session,
            ResourceConnectionFilters.AtRevision(current.TenantId, current.Id, current.Revision),
            updated,
            cancellationToken: cancellationToken);
        if (result.ModifiedCount != 1)
            return new ResourceConnectionConcurrentMutation(current.Id);

        outbox.Add(
            OutboxWrite.Create(
                new ResourceConnectionReconciliationRequestedEvent(
                    current.Id,
                    updated.Generation,
                    current.SourceResourceGroupId,
                    current.DestinationResourceGroupId)
                {
                    EventCore = EventCore.Create(current.TenantId),
                }));
        return new ResourceConnectionTopologyValid(1);
    }

    public async Task<IReadOnlyList<ResourceConnectionPlanningVersion>> ReadCascadePlanningAsync(
        LoadResourceConnectionCascadePlanningRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        RequireTransaction(session);
        return await connections
            .Find(
                session,
                ResourceConnectionFilters.ByResource(request.TenantId, request.ResourceType, request.ResourceId))
            .SortBy(item => item.Id)
            .Project(item => new ResourceConnectionPlanningVersion(item.Id, item.Revision, item.ReferenceFence))
            .ToListAsync(cancellationToken);
    }

    public async Task<CascadeConnectionsForResourceDeletionOutcome> CascadeAsync(
        CascadeConnectionsForResourceDeletionRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default)
    {
        RequireTransaction(session);
        var affected = await connections.Find(
                session,
                ResourceConnectionFilters.ByResource(request.TenantId, request.ResourceType, request.ResourceId))
            .SortBy(item => item.Id)
            .ToListAsync(cancellationToken);
        if (request.ReviewedConnections is { } reviewed)
        {
            var expected = reviewed.OrderBy(item => item.ConnectionId, StringComparer.Ordinal).ToArray();
            var actual = affected.Select(item =>
                    new ResourceConnectionPlanningVersion(item.Id, item.Revision, item.ReferenceFence))
                .ToArray();
            if (!actual.SequenceEqual(expected))
            {
                var conflicting = actual.FirstOrDefault(item => !expected.Contains(item)) ??
                    expected.FirstOrDefault(item => !actual.Contains(item)) ?? expected.FirstOrDefault();
                return new ResourceConnectionCascadeConflict(conflicting?.ConnectionId ?? request.ResourceId);
            }

            // Both connection admission and parent deletion write this registration, preventing an
            // unreviewed connection from appearing between the set read and the parent commit.
            var registration = await loadRegistration(
                new LoadRegisteredResourceRequest(request.TenantId, request.ResourceType, request.ResourceId),
                session,
                cancellationToken);
            if (registration is not null &&
                await fenceRegistration(registration, session, cancellationToken) is not
                    ResourceRegistrationSnapshotFenced)
                return new ResourceConnectionCascadeConflict(request.ResourceId);
        }

        var cascaded = 0;
        var outbox = new List<OutboxWrite>();
        foreach (var current in affected)
        {
            if (current.Lifecycle is DeletingResourceConnection)
            {
                if (request.ReviewedConnections is not null)
                {
                    var fence = await connections.UpdateOneAsync(
                        session,
                        ResourceConnectionFilters.AtPlanningVersion(
                            request.TenantId,
                            new ResourceConnectionPlanningVersion(
                                current.Id,
                                current.Revision,
                                current.ReferenceFence)),
                        Builders<ResourceConnection>.Update.Inc(item => item.ReferenceFence, 1),
                        cancellationToken: cancellationToken);
                    if (fence.ModifiedCount != 1)
                        return new ResourceConnectionCascadeConflict(current.Id);
                }

                continue;
            }

            var updated = current.BeginDeletion(timeProvider.GetUtcNow().UtcDateTime);
            var result = await connections.ReplaceOneAsync(
                session,
                ResourceConnectionFilters.AtPlanningVersion(
                    request.TenantId,
                    new ResourceConnectionPlanningVersion(current.Id, current.Revision, current.ReferenceFence)),
                updated,
                cancellationToken: cancellationToken);
            if (result.ModifiedCount != 1)
                return new ResourceConnectionCascadeConflict(current.Id);
            cascaded++;
            outbox.Add(
                OutboxWrite.Create(
                    new ResourceConnectionDeletionRequestedEvent(
                        current.Id,
                        updated.Generation,
                        current.SourceResourceGroupId,
                        current.DestinationResourceGroupId)
                    {
                        EventCore = EventCore.Create(request.TenantId),
                    }));
        }

        if (outbox.Count > 0)
            await storeOutboxWrites(session, outbox, cancellationToken);
        return new ResourceConnectionsCascaded(cascaded);
    }

    private async Task<ResolveConnectionSnapshotOutcome> ResolveSnapshotAsync(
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

    private static void RequireTransaction(IClientSessionHandle session)
    {
        if (!session.IsInTransaction)
            throw new InvalidOperationException("A connection mutation requires an active transaction.");
    }
}
