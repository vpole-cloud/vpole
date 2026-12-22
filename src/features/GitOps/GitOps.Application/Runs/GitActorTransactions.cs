// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;

namespace Pole.Features.GitOps.Application.Runs;

/// <summary>Gives a command of a Git actor its part in the transaction: the Git checks, receipt and audit records.</summary>
internal sealed class GitActorTransactions(
    IGitOpsMutations git,
    AppendTenantAuditRecords appendAuditRecords
) : IActorTransactionFactory
{
    public IActorTransaction? Create(Actor actor) => actor switch
    {
        GitOperationActor operation => new OperationTransaction(operation.Operation, git, appendAuditRecords),
        GitRemovalActor removal => new RemovalTransaction(removal, git, appendAuditRecords),
        _ => null,
    };

    private sealed class OperationTransaction(
        GitOperation operation,
        IGitOpsMutations git,
        AppendTenantAuditRecords appendAuditRecords
    ) : IActorTransaction
    {
        public async Task<EnterActorOutcome> EnterAsync(
            IClientSessionHandle session,
            CancellationToken cancellationToken) =>
            await git.BeginAsync(operation, session, cancellationToken) is { } stopped
                ? new GitActorDeclined(stopped)
                : new ActorEntered();

        public async Task<CompleteActorOutcome> CompleteAsync(
            ActorMutation mutation,
            IClientSessionHandle session,
            CancellationToken cancellationToken)
        {
            await AppendAsync(
                mutation,
                new AuditSource(operation.Context.TenantId, operation.Context.SourceId, operation.Context.RunId),
                appendAuditRecords,
                session,
                cancellationToken);
            var completed = await git.CompleteAsync(
                new CompleteGitOperationRequest(
                    operation,
                    new GitOperationResult(operation.ResourceId, Changed: mutation.Entries.Count > 0)),
                session,
                cancellationToken);
            return completed.Applied ? new ActorCompleted() : new GitActorDeclined(completed);
        }
    }

    // The lifecycle executor owns the transaction and writes the receipt after the provider returns.
    private sealed class RemovalTransaction(
        GitRemovalActor removal,
        IGitOpsMutations git,
        AppendTenantAuditRecords appendAuditRecords
    ) : IActorTransaction
    {
        public async Task<EnterActorOutcome> EnterAsync(
            IClientSessionHandle session,
            CancellationToken cancellationToken) =>
            await git.AuthorizeAsync(
                new AuthorizeGitResourceMutationRequest(
                    removal.Authority.TenantId,
                    removal.Resource.Address.Kind,
                    removal.Resource.ResourceId,
                    Lifecycle: removal.Authority,
                    LifecycleEffect: GitLifecycleMutationEffect.Remove),
                session,
                cancellationToken)
                ? new ActorEntered()
                : new GitActorDeclined(new GitOperationResult(removal.Resource.ResourceId, new StaleGitExecution()));

        public async Task<CompleteActorOutcome> CompleteAsync(
            ActorMutation mutation,
            IClientSessionHandle session,
            CancellationToken cancellationToken)
        {
            await AppendAsync(
                mutation,
                new AuditSource(removal.Authority.TenantId, removal.Authority.SourceId, removal.Authority.RunId),
                appendAuditRecords,
                session,
                cancellationToken);
            return new ActorCompleted();
        }
    }

    private sealed record AuditSource(
        string TenantId,
        string SourceId,
        string RunId
    );

    private static Task AppendAsync(
        ActorMutation mutation,
        AuditSource source,
        AppendTenantAuditRecords appendAuditRecords,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (mutation.TenantId != source.TenantId)
            throw new InvalidOperationException("A Git command recorded a change of another tenant.");
        return appendAuditRecords(
            mutation.RecordsOf(AuditSourceTypes.GitOpsRun(source.SourceId, source.RunId)),
            session,
            cancellationToken);
    }
}
