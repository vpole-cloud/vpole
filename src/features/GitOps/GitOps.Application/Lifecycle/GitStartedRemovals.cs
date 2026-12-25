// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.GitOps.Application.Mongo;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;

namespace Pole.Features.GitOps.Application.Lifecycle;

/// <summary>
///     Removals that an earlier run started and did not finish, because the source moved on while the resource was still
///     being deleted. A started removal is proven by the receipt that was stored together with the deletion request, for
///     the same source and the same resource ID. Nothing here asks a provider to delete.
/// </summary>
public sealed class GitStartedRemovals(
    IMongoCollection<ManagedDeclaration> inventory,
    IMongoCollection<GitOperationReceipt> receipts,
    IMongoCollection<GitSynchronizationState> states,
    GitLifecycleResources resources
)
{
    /// <summary>
    ///     Releases the entries whose resource no longer exists and completes the operations that removed them. Call it
    ///     only in a transaction that already wrote the execution fence of the run.
    /// </summary>
    internal async Task ReleaseGoneAsync(GitRunStamp run, IClientSessionHandle session, CancellationToken ct)
    {
        GitTransactionGuard.Require(session);
        var (tenant, source) = (run.Source.TenantId, run.Source.SourceId);
        var pending = await inventory.Find(session, ManagedDeclarationFilters.PendingRemoval(tenant, source))
            .ToListAsync(ct);
        foreach (var removal in await LoadAsync(run.Source, pending, session, ct))
        {
            if (await resources.ReadAsync(tenant, removal.Resource, session, ct) is not GitLifecycleResourceAbsent)
                continue;

            await inventory.DeleteOneAsync(
                session,
                ManagedDeclarationFilters.SourceInventory(tenant, source) &
                ManagedDeclarationFilters.Resource(tenant, removal.Resource.Kind, removal.Resource.ResourceId),
                cancellationToken: ct);
            var state = await states.FindOneAndUpdateAsync(
                session,
                GitRepositoryFilters.ActiveState(run),
                Builders<GitSynchronizationState>.Update.Inc(item => item.InventoryRevision, 1),
                new FindOneAndUpdateOptions<GitSynchronizationState> { ReturnDocument = ReturnDocument.After },
                ct);
            await receipts.InsertManyAsync(
                session,
                removal.Begun.Select(item => Completed(item, state.InventoryRevision)),
                cancellationToken: ct);
        }
    }

    /// <summary>The IDs of the resources among <paramref name="entries" /> that are still being deleted.</summary>
    internal async Task<IReadOnlySet<string>> StillDeletingAsync(
        GitSourceIdentity source,
        IReadOnlyCollection<ManagedDeclaration> entries,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var deleting = new HashSet<string>(StringComparer.Ordinal);
        foreach (var removal in await LoadAsync(source, entries, session, ct))
            if (await resources.ReadAsync(source.TenantId, removal.Resource, session, ct) is GitLifecycleResourceSnapshot
                {
                    Presence: GitLifecyclePresence.Deleting,
                })
                deleting.Add(removal.Resource.ResourceId);
        return deleting;
    }

    private async Task<IReadOnlyList<StartedRemoval>> LoadAsync(
        GitSourceIdentity source,
        IReadOnlyCollection<ManagedDeclaration> entries,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        if (entries.Count == 0)
            return [];

        var stored = await receipts.Find(
                session,
                GitLifecycleCleanupFilters.RemovalReceipts(source, entries.Select(item => item.ResourceId)))
            .ToListAsync(ct);
        var finished = stored.Where(item => item.Lifecycle!.Step == GitLifecycleStep.RemovalCompleted)
            .Select(item => (item.RunId, item.Lifecycle!.ActionId))
            .ToHashSet();
        var begun = stored.Where(item => item.Lifecycle!.Step == GitLifecycleStep.BeginRemoval &&
                !finished.Contains((item.RunId, item.Lifecycle.ActionId)))
            .ToLookup(item => item.Lifecycle!.Subject);
        return entries.Select(item => new GitResourceIdentity(item.Kind, item.Name, item.ResourceId))
            .Where(begun.Contains)
            .Select(resource => new StartedRemoval(resource, begun[resource].ToArray()))
            .ToArray();
    }

    // The completion belongs to the run and the approval that requested the deletion.
    private static GitOperationReceipt Completed(GitOperationReceipt begun, long inventoryRevision)
    {
        var effect = begun.Lifecycle!;
        return begun with
        {
            Id = GitLifecycleExecutor.ReceiptId(
                new GitSourceIdentity(begun.TenantId, begun.SourceId),
                begun.RunId,
                effect.ActionId,
                GitLifecycleStep.RemovalCompleted),
            Phase = GitLifecycleExecutor.ReceiptPhase(effect.ActionId, GitLifecycleStep.RemovalCompleted),
            Lifecycle = effect with
            {
                Sequence = checked(effect.Sequence + 1),
                Step = GitLifecycleStep.RemovalCompleted,
                Postcondition = null,
                InventoryRevision = inventoryRevision,
                RelatedVersions = [],
            },
        };
    }

    private sealed record StartedRemoval(
        GitResourceIdentity Resource,
        IReadOnlyList<GitOperationReceipt> Begun
    );
}
