// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.SourceBuilds.Application.Common;
using Pole.Features.SourceBuilds.Application.Mongo;
using Pole.Features.SourceBuilds.Contracts;
using Pole.Features.SourceBuilds.Domain;
using Pole.ResultType;

namespace Pole.Features.SourceBuilds.Application.Execution;

internal sealed class MongoCompleteSourceBuildJobOnDeployment(
    IMongoCollection<SourceBuildJob> jobs,
    MongoRunTransaction transactions,
    StoreOutboxWrites storeOutboxWrites
)
{
    public Task InvokeAsync(
        SourceBuildDeploymentCompletion completion,
        CancellationToken cancellationToken = default) => transactions.InvokeOutcomeAsync<Unit>(
        async (transaction, ct) =>
        {
            var job = await jobs.Find(
                    transaction.Session,
                    SourceBuildJobFilters.DeployingRelease(completion.TenantId, completion.ReleaseId))
                .FirstOrDefaultAsync(ct);
            if (job is null)
                return transaction.Commit(Unit.Value);

            var terminal = completion.ReleaseOutcome switch
            {
                SourceBuildReleaseOutcome.Succeeded => job.Succeed(completion.CompletedAtUtc),
                SourceBuildReleaseOutcome.Failed => job.Fail(
                    SourceBuildPhase.Deploying,
                    "WebServiceDeploymentFailed",
                    completion.FailureMessage ?? "Web service deployment failed.",
                    completion.CompletedAtUtc),
                SourceBuildReleaseOutcome.Superseded => job.Fail(
                    SourceBuildPhase.Deploying,
                    "ReleaseSuperseded",
                    "A newer change to the web service replaced this release before its deployment completed.",
                    completion.CompletedAtUtc),
                _ => throw new ArgumentOutOfRangeException(
                    nameof(completion),
                    completion.ReleaseOutcome,
                    "Unknown release outcome."),
            };
            // A concurrent change of the job, such as a lease renewal, does not end here: MongoDB reports a write
            // conflict, and the transaction runs again from the read above.
            var replacement = await jobs.ReplaceOneAsync(
                transaction.Session,
                SourceBuildJobFilters.DeployingReleaseAtUpdatedAt(job),
                terminal,
                cancellationToken: ct);
            if (replacement.ModifiedCount != 1)
                return transaction.Commit(Unit.Value);

            await storeOutboxWrites(transaction.Session, [OutboxWrite.Create(terminal.ToStateChangedEvent())], ct);
            return transaction.Commit(Unit.Value);
        },
        cancellationToken);
}
