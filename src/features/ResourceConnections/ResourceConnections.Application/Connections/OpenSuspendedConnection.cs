// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Outbox.Contracts;
using Pole.Features.ResourceConnections.Application.Common;
using Pole.Features.ResourceConnections.Application.Mongo;
using Pole.Features.ResourceConnections.Application.Topology;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Workloads;

namespace Pole.Features.ResourceConnections.Application.Connections;

internal sealed record ConnectionHasToWait;

internal sealed record ConnectionCannotReturn;

internal union OpenConnectionOutcome(
    ConnectionTargetSnapshot,
    ConnectionHasToWait,
    ConnectionCannotReturn);

/// <summary>
///     Tries again to open a connection that stayed suspended although neither of its ends is deleted. It never deletes
///     one: a user can, and sees it.
/// </summary>
public delegate Task ResumeResourceConnection(ResourceConnection connection, CancellationToken cancellationToken);

internal sealed class MongoOpenSuspendedConnection(
    IMongoCollection<ResourceConnection> connections,
    ResourceConnectionSnapshots snapshots,
    FenceRegisteredResource fenceResource,
    RunMongoOutcomeTransaction<bool> transactions,
    StoreOutboxWrites storeOutboxWrites
)
{
    public Task ResumeAsync(ResourceConnection observed, CancellationToken cancellationToken) => transactions(
        async (transaction, ct) =>
        {
            var current = await connections.Find(
                    transaction.Session,
                    ResourceConnectionFilters.AtRevision(observed.TenantId, observed.Id, observed.Revision))
                .FirstOrDefaultAsync(ct);
            if (current is null ||
                await OpenAsync(current, transaction.Session, ct) is not ConnectionTargetSnapshot target)
                return transaction.Abort(false);

            var resumed = current.Resume(target);
            if (!await ReplaceAsync(current, resumed, transaction.Session, ct))
                return transaction.Abort(false);
            await storeOutboxWrites(transaction.Session, [resumed.ToLifecycleEvent(current)], ct);
            return transaction.Commit(true);
        },
        cancellationToken);

    /// <summary>Where the connection leads now, when neither of its ends is deleted.</summary>
    public async Task<OpenConnectionOutcome> OpenAsync(
        ResourceConnection connection,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (connection.Lifecycle is not SuspendedResourceConnection { WaitsForRestore: false })
            return new ConnectionHasToWait();

        // A change of an endpoint writes the registration too, but it does not look at a suspended connection. So the
        // address that is read here cannot be outdated when this transaction commits.
        foreach (var (type, id) in new[]
                 {
                     (connection.SourceResourceTypeId, connection.SourceResourceId),
                     (connection.DestinationResourceTypeId, connection.DestinationResourceId),
                 }.Distinct())
            if (await fenceResource(
                    new FenceRegisteredResourceRequest(connection.TenantId, ResourceTypeId.Create(type), id),
                    session,
                    cancellationToken) is null)
                return new ConnectionCannotReturn();

        return await snapshots.ResolveAsync(connection, session, cancellationToken) switch
        {
            ConnectionTargetSnapshot target => target,
            ResourceConnectionEndpointMissing => new ConnectionCannotReturn(),
            // A resource that is not deleted always has its placement, so nothing final is decided here.
            ResourceConnectionSourceHasNoPlacements or ResourceConnectionDestinationHasNoPlacement
                or ResourceConnectionDestinationDeletingConflict => new ConnectionHasToWait(),
        };
    }

    public async Task<bool> ReplaceAsync(
        ResourceConnection current,
        ResourceConnection updated,
        IClientSessionHandle session,
        CancellationToken cancellationToken) => (await connections.ReplaceOneAsync(
        session,
        ResourceConnectionFilters.AtPlanningVersion(
            current.TenantId,
            new ResourceConnectionPlanningVersion(current.Id, current.Revision, current.ReferenceFence)),
        updated,
        cancellationToken: cancellationToken)).ModifiedCount == 1;
}
