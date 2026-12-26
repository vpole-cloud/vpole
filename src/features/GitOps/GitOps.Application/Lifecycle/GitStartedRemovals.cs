// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.GitOps.Application.Mongo;
using Pole.Features.GitOps.Application.Runs;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;

namespace Pole.Features.GitOps.Application.Lifecycle;

/// <summary>A removal that has started and is not completed; <c>Gone</c> means that its resource no longer exists.</summary>
internal sealed record GitStartedRemoval(
    GitResourceIdentity Resource,
    bool Gone,
    IReadOnlyList<GitOperationReceipt> Begun
);

/// <summary>
///     Removals that an earlier run started and did not finish, because the source moved on while the resource was still
///     being deleted. A started removal is proven by the receipt that was stored together with the deletion request, for
///     the same source and the same resource ID. Nothing here asks a provider to delete.
/// </summary>
public sealed class GitStartedRemovals(
    GitRunStore runs,
    IMongoCollection<ManagedDeclaration> inventory,
    IMongoCollection<GitOperationReceipt> receipts,
    IMongoCollection<GitSynchronizationState> states,
    GitLifecycleResources resources,
    MongoRunTransaction transactions
)
{
    /// <summary>
    ///     Releases what is gone before a run accepts a new snapshot, so that a declaration that returned gets a new
    ///     resource ID. False means that the run lost its claim.
    /// </summary>
    internal Task<bool> ReleaseGoneAsync(GitRunHandle handle, CancellationToken ct) =>
        transactions.InvokeOutcomeAsync<bool>(
            async (tx, token) =>
            {
                if (await runs.TouchAsync(handle, tx.Session, token) is not { } run)
                    return tx.Abort(false);

                var source = run.Stamp.Source;
                var owned = await inventory.Find(
                        tx.Session,
                        ManagedDeclarationFilters.SourceInventory(source.TenantId, source.SourceId))
                    .ToListAsync(token);
                var started = await FindAsync(source, owned, tx.Session, token);
                await ReleaseAsync(run.Stamp, started.Where(item => item.Gone), tx.Session, token);
                return tx.Commit(true);
            },
            ct);

    /// <summary>
    ///     Finds started removals among the entries of a source. A resource that is active, or that its provider cannot
    ///     read, is not one of them.
    /// </summary>
    internal async Task<IReadOnlyList<GitStartedRemoval>> FindAsync(
        GitSourceIdentity source,
        IReadOnlyCollection<ManagedDeclaration> entries,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var stored = await receipts.Find(session, GitLifecycleCleanupFilters.RemovalReceipts(source)).ToListAsync(ct);
        var finished = stored.Where(item => item.Lifecycle!.Step == GitLifecycleStep.RemovalCompleted)
            .Select(item => (item.RunId, item.Lifecycle!.ActionId))
            .ToHashSet();
        var begun = stored.Where(item => item.Lifecycle!.Step == GitLifecycleStep.BeginRemoval &&
                !finished.Contains((item.RunId, item.Lifecycle.ActionId)))
            .ToLookup(item => item.Lifecycle!.Subject);

        var started = new List<GitStartedRemoval>();
        foreach (var entry in entries.Where(item => item.Materialization == GitResourceMaterialization.Created))
        {
            var resource = new GitResourceIdentity(entry.Kind, entry.Name, entry.ResourceId);
            if (!begun.Contains(resource))
                continue;

            var read = await resources.ReadAsync(source.TenantId, resource, session, ct);
            if (read is GitLifecycleResourceAbsent or GitLifecycleResourceSnapshot
                {
                    Presence: GitLifecyclePresence.Deleting,
                })
                started.Add(
                    new GitStartedRemoval(resource, read is GitLifecycleResourceAbsent, begun[resource].ToArray()));
        }

        return started;
    }

    /// <summary>
    ///     Releases the entries of <paramref name="gone" /> and completes the operations that removed them. Call it only
    ///     in a transaction that already wrote the execution fence of the run.
    /// </summary>
    internal async Task ReleaseAsync(
        GitRunStamp run,
        IEnumerable<GitStartedRemoval> gone,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        GitTransactionGuard.Require(session);
        var (tenant, source) = (run.Source.TenantId, run.Source.SourceId);
        foreach (var removal in gone)
        {
            await inventory.DeleteOneAsync(
                session,
                ManagedDeclarationFilters.SourceInventory(tenant, source) & ManagedDeclarationFilters.Resource(
                    tenant,
                    removal.Resource.Kind,
                    removal.Resource.ResourceId),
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
}
