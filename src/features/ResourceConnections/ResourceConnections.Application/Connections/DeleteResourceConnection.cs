// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Audit.Contracts;
using Pole.Features.Events.Abstractions;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Outbox.Contracts;
using Pole.Features.ResourceConnections.Application.Auditing;
using Pole.Features.ResourceConnections.Application.Declarations;
using Pole.Features.ResourceConnections.Application.Mongo;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceConnections.Events;

namespace Pole.Features.ResourceConnections.Application.Connections;

public sealed record ResourceConnectionDeletionConflict(
    string Id
);

public sealed record ResourceConnectionGitOwned(
    string Id
);

/// <summary>
///     The connection is being deleted. <paramref name="Started" /> is false when an earlier request already did it, so
///     this one changed nothing.
/// </summary>
internal sealed record ResourceConnectionDeletion(
    ResourceConnection Connection,
    bool Started
);

internal union BeginResourceConnectionDeletionOutcome(
    ResourceConnectionDeletion,
    ResourceConnectionDeletionConflict,
    ResourceConnectionGitOwned);

internal sealed class MongoBeginResourceConnectionDeletion(
    IMongoCollection<ResourceConnection> connections,
    StoreOutboxWrites storeOutboxWrites,
    IGitOwnership git,
    TimeProvider timeProvider
)
{
    public Task<ResourceConnection?> LoadAsync(
        string tenantId,
        string connectionId,
        IClientSessionHandle session,
        CancellationToken ct) => connections
        .Find(session, ResourceConnectionFilters.ByTenantAndId(tenantId, connectionId))
        .FirstOrDefaultAsync(ct)!;

    /// <summary>
    ///     Starts the deletion of the connection that was read in the same transaction, and writes its event. The caller
    ///     records the audit entry of a deletion that this call started.
    /// </summary>
    public async Task<BeginResourceConnectionDeletionOutcome> BeginAsync(
        ResourceConnection current,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        if (!session.IsInTransaction)
            throw new InvalidOperationException("Connection deletion requires a caller-owned transaction.");

        if (!await git.AllowsRemovalAsync(
                new GitOwnedResourceRequest(
                    current.TenantId,
                    DeclarativeResourceConnectionProvider.ResourceKind,
                    current.Id),
                session,
                ct))
            return new ResourceConnectionGitOwned(current.Id);

        if (current.Lifecycle is DeletingResourceConnection)
            return new ResourceConnectionDeletion(current, Started: false);

        var deleting = current.BeginDeletion(timeProvider.GetUtcNow().UtcDateTime);
        var replaced = await connections.ReplaceOneAsync(
            session,
            ResourceConnectionFilters.AtPlanningVersion(
                current.TenantId,
                new ResourceConnectionPlanningVersion(current.Id, current.Revision, current.ReferenceFence)),
            deleting,
            cancellationToken: ct);
        if (replaced.ModifiedCount != 1)
            return new ResourceConnectionDeletionConflict(current.Id);

        await storeOutboxWrites(
            session,
            [
                OutboxWrite.Create(
                    new ResourceConnectionDeletionRequestedEvent(
                        current.Id,
                        deleting.Generation,
                        current.SourceResourceGroupId,
                        current.DestinationResourceGroupId)
                    {
                        EventCore = EventCore.Create(current.TenantId),
                    }),
            ],
            ct);
        return new ResourceConnectionDeletion(deleting, Started: true);
    }
}
