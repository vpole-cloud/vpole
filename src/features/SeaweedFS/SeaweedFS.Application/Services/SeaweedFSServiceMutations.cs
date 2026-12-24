// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.Options;
using Pole.Database;
using Pole.Features.GitOps.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.SeaweedFS.Events;

namespace Pole.Features.SeaweedFS.Application.Services;

/// <summary>Revision-checked operations on a SeaweedFS instance.</summary>
public sealed class SeaweedFSServiceMutations(
    SeaweedFSInstanceChanges changes,
    MongoRunTransaction transactions,
    IGitOpsMutations git,
    IOptions<SeaweedFSSettings> settings,
    TimeProvider clock,
    AppendTenantAuditRecord appendAuditRecord
)
{
    public Task<SeaweedFSServiceMutationOutcome> UpdateTagsAsync(
        string tenant,
        string id,
        long expectedRevision,
        ImmutableHashSet<string> tags,
        AuditActor actor,
        CancellationToken ct) => MutateAsync(
        tenant,
        id,
        expectedRevision,
        SeaweedFSChangeOperations.Updated,
        SeaweedFSAudit.Updated,
        actor,
        (service, _) => service.IsActive ? service.ReplaceTags(tags) : SeaweedFSConflict.Lifecycle,
        service => service.IsActive && service.Tags.SetEquals(tags),
        ct);

    public Task<SeaweedFSServiceMutationOutcome> DeleteAsync(
        string tenant,
        string id,
        long expectedRevision,
        AuditActor actor,
        CancellationToken ct) => MutateAsync(
        tenant,
        id,
        expectedRevision,
        SeaweedFSChangeOperations.Deleted,
        SeaweedFSAudit.DeletionRequested,
        actor,
        (service, now) => service.Lifecycle is ActiveSeaweedFSLifecycle or PreparedSeaweedFSLifecycle
            ? service.BeginDeletion(now, settings.Value.DeletionRetention)
            : SeaweedFSConflict.Lifecycle,
        unchanged: null,
        ct);

    public Task<SeaweedFSServiceMutationOutcome> RestoreAsync(
        string tenant,
        string id,
        long expectedRevision,
        AuditActor actor,
        CancellationToken ct) => MutateAsync(
        tenant,
        id,
        expectedRevision,
        SeaweedFSChangeOperations.Restored,
        SeaweedFSAudit.Restored,
        actor,
        (service, now) => service.Lifecycle.IsRestorable(now)
            ? service.Restore(now)
            : SeaweedFSConflict.RestoreUnavailable,
        unchanged: null,
        ct);

    private Task<SeaweedFSServiceMutationOutcome> MutateAsync(
        string tenant,
        string id,
        long expectedRevision,
        string operation,
        string actionId,
        AuditActor actor,
        Func<SeaweedFSService, DateTime, SeaweedFSServiceTransition> transition,
        Func<SeaweedFSService, bool>? unchanged,
        CancellationToken ct) => ResourceDeploymentRevisionRetry.RunAsync(
        token => AttemptAsync(
            tenant,
            id,
            expectedRevision,
            operation,
            actionId,
            actor,
            transition,
            unchanged,
            token),
        outcome => SeaweedFSConflict.DeploymentChanged.Equals(outcome.Value),
        ct);

    private async Task<SeaweedFSServiceMutationOutcome> AttemptAsync(
        string tenant,
        string id,
        long expectedRevision,
        string operation,
        string actionId,
        AuditActor actor,
        Func<SeaweedFSService, DateTime, SeaweedFSServiceTransition> transition,
        Func<SeaweedFSService, bool>? unchanged,
        CancellationToken ct)
    {
        var placement = await changes.LoadPlacementAsync(tenant, id, ct);

        return await transactions.InvokeOutcomeAsync<SeaweedFSServiceMutationOutcome>(
            async (tx, token) =>
            {
                var loaded = await changes.LoadAsync(tx.Session, tenant, id, placement, token);
                if (loaded is SeaweedFSNotFound notFound)
                    return tx.Abort(notFound);
                if (loaded is SeaweedFSConflict unavailable)
                    return tx.Abort(unavailable);
                var service = (SeaweedFSService)loaded.Value;

                // Desired configuration and lifecycle of a Git-owned instance change only through its source.
                if (!await git.AuthorizeAsync(
                        new AuthorizeGitResourceMutationRequest(
                            tenant,
                            SeaweedFSResourceDeployment.GitOpsKind,
                            service.Id,
                            null),
                        tx.Session,
                        token))
                    return tx.Abort(SeaweedFSConflict.GitOwned);

                // Repeating an update that is already persisted is idempotent and needs no new revision.
                if (service.Revision == expectedRevision && unchanged?.Invoke(service) == true)
                    return tx.Commit(service.ToDto(placement));

                if (await changes.FenceAsync(tx.Session, service, token) is { } fenced)
                    return tx.Abort(fenced);
                if (service.Revision != expectedRevision)
                    return tx.Abort(SeaweedFSConflict.Revision);

                var next = transition(service, clock.GetUtcNow().UtcDateTime);
                if (next is SeaweedFSConflict rejected)
                    return tx.Abort(rejected);
                var replacement = (SeaweedFSService)next.Value;
                var audited = actionId == SeaweedFSAudit.Updated ? SeaweedFSAudit.TagChanges(service, replacement) : [];
                var record = actionId != SeaweedFSAudit.Updated || audited.Count > 0
                    ? SeaweedFSAudit.Record(replacement, actionId, actor, audited)
                    : null;

                if (service.Lifecycle is PreparedSeaweedFSLifecycle)
                {
                    var retired = await changes.CommitWithoutApplyAsync(
                        tx.Session,
                        service,
                        replacement,
                        operation,
                        token);
                    if (retired is { } conflict)
                        return tx.Abort(conflict);
                    if (record is not null)
                        await appendAuditRecord(record, tx.Session, token);
                    return tx.Commit(replacement.ToDto(placement));
                }

                var committed = await changes.CommitAsync(
                    tx.Session,
                    service,
                    replacement,
                    placement!,
                    operation,
                    bucketId: null,
                    token);
                if (committed is not PlacementSummaryDto applied)
                    return tx.Abort((SeaweedFSConflict)committed.Value);
                if (record is not null)
                    await appendAuditRecord(record, tx.Session, token);
                return tx.Commit(replacement.ToDto(applied));
            },
            ct);
    }
}

public union SeaweedFSServiceTransition(
    SeaweedFSService,
    SeaweedFSConflict);
