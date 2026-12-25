// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.GitOps.Application.Mongo;
using Pole.Features.GitOps.Application.Runs;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;

namespace Pole.Features.GitOps.Application.Lifecycle;

public sealed record GitPruneNotRequired;

public sealed record GitPruneAuthorized(
    GitWorkClaim Claim
);

public sealed record GitPruneAwaitingConfirmation(
    string PreviewId
);

public sealed record GitPruneBlocked(
    IDeclarationFailure Failure
);

public union PlanGitPruneOutcome(
    GitPruneNotRequired,
    GitPruneAuthorized,
    GitPruneAwaitingConfirmation,
    GitPruneBlocked,
    StaleGitExecution);

// Admission runs after complete acceptance and before the first resource mutation.
public sealed class GitPrunePlanning(
    GitRunStore runs,
    GitLifecyclePreviewBuilder builder,
    GitStartedRemovals startedRemovals,
    DeclarativeProviderRegistry providers,
    IMongoCollection<RepositorySource> sources,
    IMongoCollection<GitSynchronizationState> states,
    IMongoCollection<GitReconciliationRun> executions,
    IMongoCollection<ManagedDeclaration> inventory,
    IMongoCollection<GitOperationPreview> previews,
    MongoRunTransaction transactions
)
{
    public Task<PlanGitPruneOutcome> PlanAsync(GitWorkClaim claim, CancellationToken ct) =>
        transactions.InvokeOutcomeAsync<PlanGitPruneOutcome>(
            async (tx, token) =>
            {
                var run = await runs.TouchAsync(claim.Handle, tx.Session, token);
                if (run is null || run.Input is not GitInputAccepted accepted)
                    return tx.Abort(new StaleGitExecution());
                var source = await sources.Find(tx.Session, GitRepositoryFilters.SourceRevision(run.Stamp))
                    .SingleAsync(token);
                var owned = await inventory
                    .Find(tx.Session, ManagedDeclarationFilters.SourceInventory(source.TenantId, source.Id))
                    .ToListAsync(token);
                var started = await startedRemovals.FindAsync(run.Stamp.Source, owned, tx.Session, token);
                var declared = accepted.Snapshot.Resources.Select(item => (item.Kind, item.ResourceId)).ToHashSet();
                // An accepted snapshot keeps its resource IDs, so the entry of a declaration that returned stays with it.
                var returned = started.Where(item => declared.Contains((item.Resource.Kind, item.Resource.ResourceId)))
                    .ToArray();
                await startedRemovals.ReleaseAsync(
                    run.Stamp,
                    started.Except(returned).Where(item => item.Gone),
                    tx.Session,
                    token);
                if (returned.Length > 0)
                {
                    // The whole commit waits: a later run creates a new resource when this one is gone.
                    var failures = new List<(IDeclarationFailure Failure, string Code)>();
                    foreach (var removal in returned)
                        failures.Add(await ReadFailureAsync(source.TenantId, removal, tx.Session, token));
                    await BlockAsync(claim, run, failures.Select(item => item.Code), tx.Session, token);
                    return tx.Commit(new GitPruneBlocked(failures[0].Failure));
                }

                var approvalRequired = await runs.RequiresFreshHumanApprovalAsync(run, tx.Session, token);
                var removing = started.Select(item => (item.Resource.Kind, item.Resource.ResourceId)).ToHashSet();
                var pendingKinds = owned
                    .Where(item => item.PendingRemoval && !removing.Contains((item.Kind, item.ResourceId)))
                    .Select(item => item.Kind)
                    .ToHashSet(StringComparer.Ordinal);
                if (pendingKinds.Count == 0 && !approvalRequired)
                    return tx.Commit(new GitPruneNotRequired());
                if (source.Prune == GitPrunePolicy.Retain && !approvalRequired)
                {
                    var created = await inventory
                        .Find(
                            tx.Session,
                            ManagedDeclarationFilters.CreatedResources(
                                source.TenantId,
                                source.Id,
                                accepted.Snapshot.Resources.Select(item => item.ResourceId).ToArray()))
                        .Project(item => new { item.Kind, item.ResourceId })
                        .ToListAsync(token);
                    var identities = created.Select(item => (item.Kind, item.ResourceId)).ToHashSet();
                    var ambiguous = accepted.Snapshot.Resources.Any(item => pendingKinds.Contains(item.Kind) &&
                        !identities.Contains((item.Kind, item.ResourceId)));
                    if (!ambiguous)
                        return tx.Commit(new GitPruneNotRequired());
                }

                var state = await states.Find(tx.Session, GitRepositoryFilters.ActiveState(run.Stamp))
                    .SingleAsync(token);
                var outcome = await builder.BuildReconciliationAsync(
                    new GitReconciliationPreviewRequest(source, state, accepted.Snapshot),
                    tx.Session,
                    token);
                var now = await new GitDatabaseClock(sources).NowAsync(run.Stamp.Source, tx.Session, token);
                if (outcome is GitPreviewRejected rejected)
                {
                    await BlockAsync(
                        claim,
                        run,
                        [DeclarationFailureDiagnostics.CommonCode(rejected.Failure) ?? "LifecyclePreviewBlocked"],
                        tx.Session,
                        token);
                    return tx.Commit(new GitPruneBlocked(rejected.Failure));
                }

                var preview = ((GitPreviewBuilt)outcome.Value).Preview;
                if (!approvalRequired && source.Prune == GitPrunePolicy.Prune && preview.CanAuthorizePrune())
                {
                    preview = preview.AuthorizePrune(
                        new GitPreviewPolicyAuthorizationContext(source.Revision, now, run.Id));
                    var authorized = run.AuthorizePrune(preview);
                    await previews.InsertOneAsync(tx.Session, preview, cancellationToken: token);
                    await executions.ReplaceOneAsync(
                        tx.Session,
                        GitRepositoryFilters.LiveClaim(run.Stamp, claim.Handle.Identity),
                        authorized,
                        cancellationToken: token);
                    return tx.Commit(new GitPruneAuthorized(claim with { Source = source, Run = authorized }));
                }

                await previews.InsertOneAsync(tx.Session, preview, cancellationToken: token);
                var waiting
                    = run.AwaitApproval(preview).Complete(claim.Handle.Identity, GitRunCompletion.Blocked, now) with
                    {
                        Diagnostics = [new GitRunDiagnostic("AwaitingConfirmation", null, null, null)],
                    };
                await SaveAsync(waiting, state.CompleteRun(run.Stamp, GitRunCompletion.Blocked), tx.Session, token);
                return tx.Commit(new GitPruneAwaitingConfirmation(preview.Id));
            },
            ct);

    /// <summary>The kind explains itself why its resource cannot be used while it is being deleted.</summary>
    private async Task<(IDeclarationFailure Failure, string Code)> ReadFailureAsync(
        string tenant,
        GitStartedRemoval removal,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var provider = providers.Find(removal.Resource.Kind)!;
        IDeclarationFailure failure = new DeclarationManagedResourceMissing();
        if (!removal.Gone)
            failure = provider is IDeclarativeResourcePlanningProvider planning && await planning.ReadCurrentAsync(
                new ReadCurrentDeclarationRequest(
                    tenant,
                    new ResourceAddress(removal.Resource.Kind, removal.Resource.Name)),
                session,
                ct) is DeclarationReadBlocked blocked
                ? blocked.Failure
                : new DeclarationIdentityChanged();
        return (failure, DeclarationFailureDiagnostics.Code(failure, provider)!);
    }

    private async Task BlockAsync(
        GitWorkClaim claim,
        GitReconciliationRun run,
        IEnumerable<string> codes,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var state = await states.Find(session, GitRepositoryFilters.ActiveState(run.Stamp)).SingleAsync(ct);
        var now = await new GitDatabaseClock(sources).NowAsync(run.Stamp.Source, session, ct);
        var blocked = run.Complete(claim.Handle.Identity, GitRunCompletion.Blocked, now) with
        {
            Diagnostics = codes.Distinct()
                .Select(code => new GitRunDiagnostic(code, null, null, null))
                .ToImmutableArray(),
        };
        await SaveAsync(blocked, state.CompleteRun(run.Stamp, GitRunCompletion.Blocked), session, ct);
    }

    private async Task SaveAsync(
        GitReconciliationRun run,
        GitSynchronizationState state,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        await executions.ReplaceOneAsync(
            session,
            GitRepositoryFilters.Run(run.Stamp.Source.TenantId, run.Stamp.Source.SourceId, run.Id),
            run,
            cancellationToken: ct);
        await states.ReplaceOneAsync(
            session,
            GitRepositoryFilters.ActiveState(run.Stamp),
            state,
            cancellationToken: ct);
    }
}
