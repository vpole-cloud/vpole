// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Mongo;
using Pole.Features.Functions.Domain;
using Pole.Features.Quotas.Contracts;

namespace Pole.Features.Functions.Application.Lifecycle;

/// <summary>The revision keeps waiting for the next check.</summary>
public sealed record FunctionRevisionStartDeferred;

/// <summary>This was the last allowed check, and this call failed the revision.</summary>
public sealed record FunctionRevisionStartAbandoned(
    FunctionRevisionFailure Failure
);

/// <summary>
///     Another handler changed the revision after it was read: it counted the same check, or it started or failed the
///     revision. The caller must leave the revision alone, unless the stored revision has failed.
/// </summary>
public sealed record FunctionRevisionStartSuperseded;

public union RecordFunctionRevisionStartFailureOutcome(
    FunctionRevisionStartDeferred,
    FunctionRevisionStartAbandoned,
    FunctionRevisionStartSuperseded,
    QuotaExecutionError);

/// <param name="attempted">The revision as it was read before the attempt.</param>
/// <param name="failure">The temporary error that stopped the attempt.</param>
/// <param name="cancellationToken">Cancels the operation.</param>
public delegate Task<RecordFunctionRevisionStartFailureOutcome> RecordFunctionRevisionStartFailure(
    FunctionRevision attempted,
    FunctionRevisionFailure failure,
    CancellationToken cancellationToken = default);

internal sealed class MongoRecordFunctionRevisionStartFailure(
    IMongoCollection<FunctionRevision> functionRevisions,
    MongoFunctionRevisionLifecycleStore lifecycleStore,
    MongoFailFunctionRevision failFunctionRevision,
    TimeProvider timeProvider
)
{
    public async Task<RecordFunctionRevisionStartFailureOutcome> InvokeAsync(
        FunctionRevision attempted,
        FunctionRevisionFailure failure,
        CancellationToken cancellationToken = default)
    {
        if (attempted.Status is not ProvisioningFunctionRevisionStatus attemptedStatus)
            throw new ArgumentException(
                "Only a provisioning Function revision can wait for its start.",
                nameof(attempted));

        var loaded = await lifecycleStore.LoadAsync(
            attempted.TenantId,
            attempted.FunctionAppId,
            attempted.Id,
            cancellationToken);
        if (loaded is not FunctionRevisionLifecycleState state || state.App.PendingRevisionId != attempted.Id ||
            state.App.DesiredState != FunctionAppDesiredState.Enabled ||
            state.Revision.Status is not ProvisioningFunctionRevisionStatus current ||
            current.StartFailures?.Count != attemptedStatus.StartFailures?.Count)
            return new FunctionRevisionStartSuperseded();

        var unchanged = FunctionRevisionLifecycleFilters.ProvisioningAfterStartFailures(
            attempted,
            attemptedStatus.StartFailures);
        var recorded = state.Revision.RecordStartFailure(failure, timeProvider.GetUtcNow());
        if (recorded.Status is FailedFunctionRevisionStatus failed)
        {
            var outcome = await failFunctionRevision.FailAsync(state, failed.Failure, unchanged, cancellationToken);
            return outcome switch
            {
                FunctionRevisionLifecycleCompleted => new FunctionRevisionStartAbandoned(failed.Failure),
                QuotaExecutionError error => error,
                _ => new FunctionRevisionStartSuperseded(),
            };
        }

        var update = await functionRevisions.UpdateOneAsync(
            unchanged,
            Builders<FunctionRevision>.Update.Set(revision => revision.Status, recorded.Status),
            cancellationToken: cancellationToken);
        return update.MatchedCount == 1 ? new FunctionRevisionStartDeferred() : new FunctionRevisionStartSuperseded();
    }
}
