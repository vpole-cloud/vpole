// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.GitOps.Contracts;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.SeaweedFS.Application.Commands;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Mongo;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.SeaweedFS.Events;

namespace Pole.Features.SeaweedFS.Application.Lifecycle;

/// <summary>With reviewed connections, the deletion starts only while the instance has exactly these.</summary>
public sealed record SeaweedFSDeletion(
    SeaweedFSService Current,
    SeaweedFSService Replacement,
    IReadOnlyList<ResourceConnectionPlanningVersion>? ReviewedConnections = null
);

public sealed record SeaweedFSDeletionStarted;

public union BeginSeaweedFSDeletionOutcome(
    SeaweedFSDeletionStarted,
    SeaweedFSUpdateConflict,
    SeaweedFSGitOwnedConfiguration);

/// <summary>
///     Marks the instance and suspends its connections in one transaction. They close now and not at the purge: a
///     connected service cannot be changed while an active connection of it ends at a deleted instance.
/// </summary>
public delegate Task<BeginSeaweedFSDeletionOutcome> BeginSeaweedFSDeletion(
    SeaweedFSDeletion request,
    IClientSessionHandle session,
    CancellationToken cancellationToken);

internal sealed class MongoBeginSeaweedFSDeletion(
    IMongoCollection<SeaweedFSService> services,
    FenceRegisteredResource fenceRegisteredResource,
    CascadeConnectionsForResourceDeletion cascadeConnections,
    RecordResourceRetention recordRetention,
    StoreOutboxWrites storeOutboxWrites,
    IGitOwnership git
)
{
    public async Task<BeginSeaweedFSDeletionOutcome> InvokeAsync(
        SeaweedFSDeletion request,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var (current, replacement, reviewedConnections) = request;
        if (!session.IsInTransaction)
            throw new InvalidOperationException("A SeaweedFS deletion requires a transaction.");

        if (!await git.AllowsRemovalAsync(
                new GitOwnedResourceRequest(current.TenantId, SeaweedFSResourceDeployment.GitOpsKind, current.Id),
                session,
                cancellationToken))
            return new SeaweedFSGitOwnedConfiguration(current.Id);

        var keptUntil = ((DeletingSeaweedFSLifecycle)replacement.Lifecycle).DeletionDeadlineUtc;
        // A new connection writes the registration too, so none appears between the cascade and the commit.
        if (await fenceRegisteredResource(
                new FenceRegisteredResourceRequest(
                    current.TenantId,
                    SeaweedFSResourceDeployment.ResourceType,
                    current.Id),
                session,
                cancellationToken) is null)
            return new SeaweedFSUpdateConflict(current.Id);

        if (await cascadeConnections(
                new CascadeConnectionsForResourceDeletionRequest(
                    current.TenantId,
                    SeaweedFSResourceDeployment.ResourceType,
                    current.Id,
                    reviewedConnections,
                    keptUntil),
                session,
                cancellationToken) is ResourceConnectionCascadeConflict)
            return new SeaweedFSUpdateConflict(current.Id);

        var replaced = await services.ReplaceAtRevisionAsync(session, current, replacement, cancellationToken);
        if (replaced.ModifiedCount != 1)
            return new SeaweedFSUpdateConflict(current.Id);

        await recordRetention(
            new RecordResourceRetentionRequest(
                current.TenantId,
                SeaweedFSResourceDeployment.ResourceType,
                current.Id,
                keptUntil),
            session,
            cancellationToken);
        await storeOutboxWrites(
            session,
            [SeaweedFSInstanceChanges.Changed(replacement, SeaweedFSChangeOperations.Deleted, null)],
            cancellationToken);
        return new SeaweedFSDeletionStarted();
    }
}
