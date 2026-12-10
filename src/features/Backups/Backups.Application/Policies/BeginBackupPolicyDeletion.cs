// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Backups.Application.Mongo;
using Pole.Features.Backups.Domain;
using Pole.Features.Events.Abstractions;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Outbox.Contracts;

namespace Pole.Features.Backups.Application.Policies;

public sealed record DeleteBackupPolicyCommand(
    string TenantId,
    string Id,
    long ExpectedRevision
);

public sealed record BackupPolicyDeletionRequested;

public union DeleteAcceptedBackupPolicyOutcome(
    BackupPolicyDeletionRequested,
    BackupPolicyMissing,
    BackupPolicyRevisionConflict);

public union DeleteManualBackupPolicyOutcome(
    BackupPolicyDeletionRequested,
    BackupPolicyMissing,
    BackupPolicyRevisionConflict,
    BackupPolicyGitOwned);

public sealed class BeginBackupPolicyDeletion(
    IMongoCollection<BackupPolicy> policies,
    MongoRunTransaction transactions,
    IGitOpsMutations git,
    StoreOutboxWrites outbox,
    TimeProvider clock,
    BackupAuditTrail audit
)
{
    public Task<DeleteManualBackupPolicyOutcome>
        ExecuteAsync(DeleteBackupPolicyCommand command, AuditActor actor, CancellationToken ct) =>
        transactions.InvokeOutcomeAsync<DeleteManualBackupPolicyOutcome>(
            async (transaction, token) =>
            {
                if (!await git.AuthorizeAsync(
                        new(command.TenantId, BackupDeclarationKinds.Policy, command.Id),
                        transaction.Session,
                        token))
                    return transaction.Abort(new DeleteManualBackupPolicyOutcome(new BackupPolicyGitOwned()));

                var accepted = await ExecuteRequestedAsync(command, actor, transaction.Session, token);
                DeleteManualBackupPolicyOutcome result = accepted switch
                {
                    BackupPolicyDeletionRequested success => success,
                    BackupPolicyMissing error => error,
                    BackupPolicyRevisionConflict error => error,
                };
                return result is BackupPolicyDeletionRequested ? transaction.Commit(result) : transaction.Abort(result);
            },
            ct);

    /// <summary>
    ///     A requested deletion, from the API or GitOps: the first request that starts stopping the policy is
    ///     recorded; a repeated request is not.
    /// </summary>
    public async Task<DeleteAcceptedBackupPolicyOutcome> ExecuteRequestedAsync(
        DeleteBackupPolicyCommand command,
        AuditActor actor,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var (result, started) = await BeginAsync(command, session, ct);
        if (started is not null)
            await audit.PolicyDeletionRequestedAsync(started, actor, session, ct);
        return result;
    }

    /// <summary>An automatic deletion, such as the source resource being unregistered; it is not recorded.</summary>
    public async Task<DeleteAcceptedBackupPolicyOutcome> ExecuteAcceptedAsync(
        DeleteBackupPolicyCommand command,
        IClientSessionHandle session,
        CancellationToken ct) => (await BeginAsync(command, session, ct)).Result;

    private async Task<(DeleteAcceptedBackupPolicyOutcome Result, BackupPolicy? Started)> BeginAsync(
        DeleteBackupPolicyCommand command,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var filter = BackupConfigurationFilters<BackupPolicy>.AtRevision(
            command.TenantId,
            command.Id,
            command.ExpectedRevision);
        var current = await policies.Find(session, BackupsFilters<BackupPolicy>.ById(command.TenantId, command.Id))
            .SingleOrDefaultAsync(ct);
        if (current is null)
            return (new BackupPolicyMissing(), null);
        if (current.Revision != command.ExpectedRevision)
            return (new BackupPolicyRevisionConflict(), null);
        if (current.Deleting)
            return (new BackupPolicyDeletionRequested(), null);

        var eventCore = EventCore.Create(command.TenantId);
        var retiring = current.BeginStopping(
            new BackupExecutionOrigin(eventCore.TraceId, eventCore.CorrelationId),
            clock.GetUtcNow().UtcDateTime);
        var saved = await policies.ReplaceOneAsync(session, filter, retiring, cancellationToken: ct);
        if (saved.MatchedCount != 1)
            return (new BackupPolicyRevisionConflict(), null);

        await outbox(session, BackupPolicyNotifications.Changed(retiring), ct);
        return (new BackupPolicyDeletionRequested(), retiring);
    }
}
