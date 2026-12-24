// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Options;
using Pole.Database;
using Pole.Features.GitOps.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.SeaweedFS.Events;

namespace Pole.Features.SeaweedFS.Application.Services;

/// <summary>The revision-checked deletion of a SeaweedFS instance.</summary>
public sealed class SeaweedFSServiceMutations(
    SeaweedFSInstanceChanges changes,
    MongoRunTransaction transactions,
    IGitOpsMutations git,
    IOptions<SeaweedFSSettings> settings,
    TimeProvider clock,
    AppendTenantAuditRecord appendAuditRecord
)
{
    public Task<SeaweedFSServiceMutationOutcome> DeleteAsync(
        string tenant,
        string id,
        long expectedRevision,
        AuditActor actor,
        CancellationToken ct) => ResourceDeploymentRevisionRetry.RunAsync(
        token => AttemptAsync(tenant, id, expectedRevision, actor, token),
        outcome => SeaweedFSConflict.DeploymentChanged.Equals(outcome.Value),
        ct);

    private async Task<SeaweedFSServiceMutationOutcome> AttemptAsync(
        string tenant,
        string id,
        long expectedRevision,
        AuditActor actor,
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

                if (await changes.FenceAsync(tx.Session, service, token) is { } fenced)
                    return tx.Abort(fenced);
                if (service.Revision != expectedRevision)
                    return tx.Abort(SeaweedFSConflict.Revision);

                if (service.Lifecycle is not (ActiveSeaweedFSLifecycle or PreparedSeaweedFSLifecycle))
                    return tx.Abort(SeaweedFSConflict.Lifecycle);
                var replacement = service.BeginDeletion(clock.GetUtcNow().UtcDateTime, settings.Value.DeletionRetention);
                var record = SeaweedFSAudit.Record(replacement, SeaweedFSAudit.DeletionRequested, actor);

                if (service.Lifecycle is PreparedSeaweedFSLifecycle)
                {
                    var retired = await changes.CommitWithoutApplyAsync(
                        tx.Session,
                        service,
                        replacement,
                        SeaweedFSChangeOperations.Deleted,
                        token);
                    if (retired is { } conflict)
                        return tx.Abort(conflict);
                    await appendAuditRecord(record, tx.Session, token);
                    return tx.Commit(replacement.ToDto(placement));
                }

                var committed = await changes.CommitAsync(
                    tx.Session,
                    service,
                    replacement,
                    placement!,
                    SeaweedFSChangeOperations.Deleted,
                    bucketId: null,
                    token);
                if (committed is not PlacementSummaryDto applied)
                    return tx.Abort((SeaweedFSConflict)committed.Value);
                await appendAuditRecord(record, tx.Session, token);
                return tx.Commit(replacement.ToDto(applied));
            },
            ct);
    }
}
