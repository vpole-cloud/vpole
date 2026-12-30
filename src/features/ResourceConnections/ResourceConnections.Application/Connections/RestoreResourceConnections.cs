// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Audit.Contracts;
using Pole.Features.Outbox.Contracts;
using Pole.Features.ResourceConnections.Application.Auditing;
using Pole.Features.ResourceConnections.Application.Common;
using Pole.Features.ResourceConnections.Application.Mongo;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Workloads;

namespace Pole.Features.ResourceConnections.Application.Connections;

internal sealed class MongoRestoreResourceConnections(
    IMongoCollection<ResourceConnection> connections,
    MongoOpenSuspendedConnection opening,
    MongoResourceDeletionConnections descriptions,
    ResourceConnectionAuditEntries auditEntries,
    AppendTenantAuditRecords appendAuditRecords,
    IActorContext actors,
    StoreOutboxWrites storeOutboxWrites,
    TimeProvider timeProvider
)
{
    public async Task<RestoreConnectionsForResourceOutcome> RestoreAsync(
        RestoreConnectionsForResourceRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (!session.IsInTransaction)
            throw new InvalidOperationException("Connections are restored in the transaction of their resource.");

        var affected = await connections.Find(
                session,
                ResourceConnectionFilters.ByResource(request.TenantId, request.ResourceType, request.ResourceId))
            .SortBy(item => item.Id)
            .ToListAsync(cancellationToken);
        var outbox = new List<OutboxWrite>();
        var lost = new List<ResourceConnection>();
        foreach (var current in affected.Where(item => item.Lifecycle is SuspendedResourceConnection))
        {
            var restored = current.RestoreEnd(request.ResourceType, request.ResourceId);
            var updated = await opening.OpenAsync(restored, session, cancellationToken) switch
            {
                ConnectionTargetSnapshot target => restored.Resume(target),
                ConnectionCannotReturn => restored.BeginDeletion(timeProvider.GetUtcNow().UtcDateTime),
                ConnectionHasToWait => restored,
            };
            if (!await opening.ReplaceAsync(current, updated, session, cancellationToken))
                return new ResourceConnectionCascadeConflict(current.Id);

            outbox.Add(updated.ToLifecycleEvent(current));
            if (updated.Lifecycle is DeletingResourceConnection)
                lost.Add(updated);
        }

        if (outbox.Count > 0)
            await storeOutboxWrites(session, outbox, cancellationToken);
        await RecordLostAsync(lost, session, cancellationToken);
        var (visible, hiddenCount) = await descriptions.DescribeAsync(request.TenantId, lost, cancellationToken);
        return new LostResourceConnections(visible, hiddenCount);
    }

    private async Task RecordLostAsync(
        IReadOnlyList<ResourceConnection> lost,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (lost.Count == 0)
            return;
        if (actors.Current is not UserActor user)
            throw new InvalidOperationException("Only a user restores a deleted resource.");

        var records = new List<AppendTenantAuditRecordRequest>();
        foreach (var connection in lost)
            records.AddRange(
                (await auditEntries.MutationAsync(
                    connection,
                    ResourceConnectionAudit.DeletionRequested,
                    session,
                    cancellationToken)).RecordsOf(new AuditUserActor(user.UserId, user.Email)));
        await appendAuditRecords(records, session, cancellationToken);
    }
}
