// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceGroups.Application.Common;
using Pole.Features.ResourceGroups.Application.Kubernetes;
using Pole.Features.ResourceGroups.Application.Mongo;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.ResourceGroups.Domain;
using Pole.ResultType;

namespace Pole.Features.ResourceGroups.Application.RuntimeCells;

public sealed class RuntimeCellLifecyclePersistence(
    IMongoCollection<RuntimeCell> runtimeCells,
    StoreOutboxWrites storeOutboxWrites,
    ApplyDeploymentTargetReferenceChanges applyDeploymentTargetReferenceChanges,
    RunMongoOutcomeTransaction<Unit> runUnitTransaction,
    RunMongoOutcomeTransaction<bool> runBooleanTransaction,
    TimeProvider timeProvider
)
{
    public async Task<RuntimeCell?> LoadAsync(
        string tenantId,
        string runtimeCellId,
        CancellationToken cancellationToken = default) => await runtimeCells
        .Find(RuntimeCellFilters.ByTenantAndId(tenantId, runtimeCellId))
        .FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    ///     Records that something other than a missing answer is wrong with the cell. The check that saw it need not be
    ///     the one of the cell itself. The state of the cell does not change. Its own checks may only get no answer from
    ///     now on, and that must not hide what is already known.
    /// </summary>
    public Task RecordOtherFailureAsync(RuntimeCell runtimeCell) => runtimeCells.UpdateOneAsync(
        RuntimeCellFilters.OnlyMissingAnswers(runtimeCell),
        Builders<RuntimeCell>.Update.Set(cell => cell.OnlyMissingAnswersSinceReady, false),
        // The caller may already be stopping, and the next check may see nothing.
        cancellationToken: CancellationToken.None);

    public Task PersistReconciliationAsync(
        RuntimeCell runtimeCell,
        long generation,
        RuntimeCellEnsureOutcome namespaceOutcome,
        CancellationToken cancellationToken = default) => runUnitTransaction(
        async (transaction, ct) =>
        {
            if (namespaceOutcome is Unit)
            {
                var ready = runtimeCell.MarkReady(generation, timeProvider.GetUtcNow().UtcDateTime);
                var replacement = await runtimeCells.ReplaceOneAsync(
                    transaction.Session,
                    RuntimeCellFilters.AtReconciliationAttempt(runtimeCell),
                    ready,
                    cancellationToken: ct);
                if (replacement.ModifiedCount == 1)
                    await storeOutboxWrites(transaction.Session, [OutboxWrite.Create(ready.ToReadyEvent())], ct);

                return transaction.Commit(Unit.Value);
            }

            var failed = Fail(runtimeCell, generation, namespaceOutcome, timeProvider.GetUtcNow().UtcDateTime);
            var failureWrite = await runtimeCells.ReplaceOneAsync(
                transaction.Session,
                RuntimeCellFilters.AtReconciliationAttempt(runtimeCell),
                failed,
                cancellationToken: ct);
            if (failureWrite.ModifiedCount == 1)
                await storeOutboxWrites(
                    transaction.Session,
                    [
                        failed.State is VerifyingRuntimeCellState
                            ? failed.ToVerificationWrite()
                            : OutboxWrite.Create(failed.ToReconciliationFailedEvent()),
                    ],
                    ct);

            return transaction.Commit(Unit.Value);
        },
        cancellationToken);

    public Task<bool> PersistDeletionAsync(
        RuntimeCell runtimeCell,
        long generation,
        RuntimeCellDeleteOutcome namespaceOutcome,
        CancellationToken cancellationToken = default) => runBooleanTransaction(
        async (transaction, ct) =>
        {
            if (namespaceOutcome is RuntimeCellNamespaceDeletionPending)
            {
                var checkedAt = timeProvider.GetUtcNow().UtcDateTime;
                // BSON dates retain milliseconds. State and JSON event must carry the same canonical due time.
                var due = checkedAt.AddSeconds(5);
                var remainder = due.Ticks % TimeSpan.TicksPerMillisecond;
                if (remainder != 0)
                    due = due.AddTicks(TimeSpan.TicksPerMillisecond - remainder);
                var pending = runtimeCell.ScheduleDeletionCheck(generation, checkedAt, due);
                var pendingWrite = await runtimeCells.ReplaceOneAsync(
                    transaction.Session,
                    RuntimeCellFilters.AtDeletionCheck(runtimeCell),
                    pending,
                    cancellationToken: ct);
                if (pendingWrite.ModifiedCount == 1)
                    await storeOutboxWrites(
                        transaction.Session,
                        [
                            OutboxWrite.Create(
                                pending.ToDeletionRequestedEvent(),
                                RuntimeCellPendingKey.DeletionCheck(
                                    pending.Id,
                                    generation,
                                    ((DeletingRuntimeCellState)pending.State).CheckSequence)),
                        ],
                        ct);
                return transaction.Commit(false);
            }

            if (namespaceOutcome is not Unit)
            {
                var attemptedAtUtc = timeProvider.GetUtcNow().UtcDateTime;
                var failed = runtimeCell.MarkFailed(
                    generation,
                    RuntimeCellOperation.Deletion,
                    DeleteFailureCode(namespaceOutcome),
                    "The Kubernetes namespace deletion attempt failed.",
                    attemptedAtUtc,
                    attemptedAtUtc.Add(RetryDelay(runtimeCell.ConsecutiveFailures + 1)));
                await runtimeCells.ReplaceOneAsync(
                    transaction.Session,
                    RuntimeCellFilters.AtDeletionCheck(runtimeCell),
                    failed,
                    cancellationToken: ct);
                return transaction.Commit(false);
            }

            var deleted = runtimeCell.MarkDeleted(generation, timeProvider.GetUtcNow().UtcDateTime);
            var replacement = await runtimeCells.ReplaceOneAsync(
                transaction.Session,
                RuntimeCellFilters.AtDeletionCheck(runtimeCell),
                deleted,
                cancellationToken: ct);
            if (replacement.ModifiedCount == 0)
                return transaction.Commit(false);

            var unregister = await applyDeploymentTargetReferenceChanges(
                new ApplyDeploymentTargetReferenceChangesRequest(
                    Owner: new DeploymentTargetReferenceOwner(
                        ResourcePlacementReferenceOwnerTypes.RuntimeCell,
                        runtimeCell.Id),
                    AddedDeploymentTargetIds: [],
                    RemovedDeploymentTargetIds: [runtimeCell.DeploymentTargetId]),
                session: transaction.Session,
                cancellationToken: ct);
            if (unregister is DeploymentTargetReferenceChangeRejected)
                return transaction.Abort(false);

            await storeOutboxWrites(transaction.Session, [OutboxWrite.Create(deleted.ToDeletedEvent())], ct);
            return transaction.Commit(true);
        },
        cancellationToken);

    private static RuntimeCell Fail(
        RuntimeCell runtimeCell,
        long generation,
        RuntimeCellEnsureOutcome outcome,
        DateTime attemptedAtUtc)
    {
        var failureCode = EnsureFailureCode(outcome);
        var failureMessage = outcome is RuntimeCellNetworkPolicyOwnershipConflict or RuntimeCellNetworkPolicyUnavailable
            ? "The Kubernetes ingress policy could not be established for this runtime cell."
            : "The Kubernetes namespace reconciliation attempt failed.";
        var retryNotBeforeUtc = attemptedAtUtc.Add(RetryDelay(runtimeCell.ConsecutiveFailures + 1));
        return runtimeCell.State is VerifyingRuntimeCellState
            ? runtimeCell.FailVerification(
                generation,
                failureCode,
                failureMessage,
                IsConclusive(outcome),
                attemptedAtUtc,
                retryNotBeforeUtc,
                ClusterDidNotAnswer(outcome))
            : runtimeCell.MarkFailed(
                generation,
                RuntimeCellOperation.Reconciliation,
                failureCode,
                failureMessage,
                attemptedAtUtc,
                retryNotBeforeUtc,
                ClusterDidNotAnswer(outcome));
    }

    internal static bool ClusterDidNotAnswer(RuntimeCellEnsureOutcome outcome) =>
        outcome is RuntimeCellNamespaceUnavailable { ClusterDidNotAnswer: true } or RuntimeCellNetworkPolicyUnavailable
        {
            ClusterDidNotAnswer: true,
        };

    /// <summary>
    ///     Whether the check got a clear answer that the cell must not be used: its namespace or policy belongs to
    ///     someone else, or its target is gone or disabled. Any other failure only means that the check did not finish.
    /// </summary>
    private static bool IsConclusive(RuntimeCellEnsureOutcome outcome) => outcome switch
    {
        Unit => false,
        RuntimeCellNamespaceOwnershipConflict or RuntimeCellNetworkPolicyOwnershipConflict => true,
        RuntimeCellDeploymentTargetUnavailable targetUnavailable => targetUnavailable.Reason is
            DeploymentTargetUnavailableReason.NotFound or DeploymentTargetUnavailableReason.Disabled,
        RuntimeCellNamespaceUnavailable or RuntimeCellNetworkPolicyUnavailable => false,
    };

    public static string EnsureFailureCode(RuntimeCellEnsureOutcome outcome) => outcome switch
    {
        Unit => throw new ArgumentException("A successful namespace operation has no failure code.", nameof(outcome)),
        RuntimeCellNamespaceOwnershipConflict => "NamespaceOwnershipConflict",
        RuntimeCellNamespaceUnavailable => "NamespaceOperationFailed",
        RuntimeCellDeploymentTargetUnavailable targetUnavailable => $"DeploymentTarget{targetUnavailable.Reason}",
        RuntimeCellNetworkPolicyOwnershipConflict => "NetworkPolicyOwnershipConflict",
        RuntimeCellNetworkPolicyUnavailable => "NetworkPolicyApplyFailed",
    };

    public static string DeleteFailureCode(RuntimeCellDeleteOutcome outcome) => outcome switch
    {
        Unit => throw new ArgumentException("A successful namespace operation has no failure code.", nameof(outcome)),
        RuntimeCellNamespaceOwnershipConflict => "NamespaceOwnershipConflict",
        RuntimeCellNamespaceDeletionPending => "NamespaceDeletionPending",
        RuntimeCellNamespaceUnavailable => "NamespaceOperationFailed",
    };

    /// <param name="consecutiveFailures">The failed attempts in a row, including the one that is recorded.</param>
    public static TimeSpan RetryDelay(int consecutiveFailures)
    {
        var exponent = Math.Clamp(consecutiveFailures - 1, 0, 5);
        return TimeSpan.FromSeconds(Math.Min(30 * (1 << exponent), 900));
    }
}
