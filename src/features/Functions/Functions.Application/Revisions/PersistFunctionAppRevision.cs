// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Driver;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Mongo;
using Pole.Features.Functions.Application.Declarations;
using Pole.Features.Functions.Domain;
using Pole.Features.GitOps.Contracts;

namespace Pole.Features.Functions.Application.Revisions;

public sealed record FunctionAppRevisionChanged(
    string FunctionAppId
);

public union PersistFunctionAppRevisionOutcome(
    FunctionRevision,
    FunctionAppRevisionChanged,
    FunctionAppGitOwnedConfiguration);

/// <param name="RepeatsConfiguration">
///     The candidate has the stored newest configuration, so a user may start it also for an app from Git: Git finds no
///     difference afterwards. Everything else that a user writes to such an app is refused.
/// </param>
public sealed record PersistFunctionAppRevisionRequest(
    FunctionApp Current,
    FunctionRevision Candidate,
    FunctionQuotaAllocation AdmittedQuota,
    ImmutableHashSet<string> Tags,
    DateTimeOffset UpdatedAtUtc,
    bool RepeatsConfiguration = false
);

public delegate Task<PersistFunctionAppRevisionOutcome> PersistFunctionAppRevision(
    PersistFunctionAppRevisionRequest request,
    IClientSessionHandle session,
    CancellationToken cancellationToken);

internal sealed class MongoPersistFunctionAppRevision(
    IMongoCollection<FunctionApp> functionApps,
    IMongoCollection<FunctionRevision> functionRevisions,
    StoreOutboxWrites storeOutboxWrites,
    IGitOwnership git
)
{
    public async Task<PersistFunctionAppRevisionOutcome> InvokeAsync(
        PersistFunctionAppRevisionRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var (current, candidate, admittedQuota, tags, updatedAtUtc, repeatsConfiguration) = request;
        if (!session.IsInTransaction)
            throw new InvalidOperationException("Function revision persistence requires an active transaction.");

        if (!repeatsConfiguration && !await git.AllowsApplyAsync(
                new GitOwnedResourceRequest(current.TenantId, FunctionDeclarations.Kind, current.Id),
                session,
                cancellationToken))
            return new FunctionAppGitOwnedConfiguration(current.Id);

        var update = Builders<FunctionApp>.Update
            .Set(app => app.PendingRevisionId, candidate.Id)
            .Set(app => app.DesiredState, FunctionAppDesiredState.Enabled)
            .Set(app => app.NextRevisionNumber, checked(current.NextRevisionNumber + 1))
            .Set(
                app => app.Status,
                current.ActiveRevisionId is null ? FunctionAppStatus.Provisioning : FunctionAppStatus.Updating)
            .Set(app => app.AdmittedQuota, admittedQuota)
            .Set(app => app.Tags, tags)
            .Set(app => app.UpdatedAtUtc, updatedAtUtc);
        var updated = await functionApps.UpdateOneAsync(
            session,
            FunctionAppFilters.ForPendingRevision(current),
            update,
            cancellationToken: cancellationToken);
        if (updated.MatchedCount != 1)
            return new FunctionAppRevisionChanged(current.Id);

        await functionRevisions.InsertOneAsync(session, candidate, cancellationToken: cancellationToken);
        await storeOutboxWrites(
            session,
            [
                .. current.DesiredState == FunctionAppDesiredState.Prepared
                    ? new[] { OutboxWrite.Create(current.ToCreatedEvent(candidate)) }
                    : [],
                OutboxWrite.Create(candidate.ToRevisionCreatedEvent(current)),
            ],
            cancellationToken);
        return candidate;
    }
}
