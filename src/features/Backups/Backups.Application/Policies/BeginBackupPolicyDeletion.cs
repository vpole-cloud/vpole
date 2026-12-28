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
    public Task<DeleteManualBackupPolicyOutcome> ExecuteAsync(
        DeleteBackupPolicyCommand command,
        AuditActor actor,
        CancellationToken ct) => transactions.InvokeOutcomeAsync<DeleteManualBackupPolicyOutcome>(
        async (transaction, token) =>
        {
            if (!await git.AuthorizeAsync(
                    new(command.TenantId, BackupDeclarationKinds.Policy, command.Id),
                    transaction.Session,
                    token))
                return transaction.Abort(new DeleteManualBackupPolicyOutcome(new BackupPolicyGitOwned()));

            var (accepted, started) = await BeginAsync(command, transaction.Session, token);
            if (started is not null)
                await audit.AppendAsync(
                    started.TenantId,
                    await audit.PolicyDeletionRequestedAsync(started, transaction.Session, token),
                    actor,
                    transaction.Session,
                    token);
            DeleteManualBackupPolicyOutcome result = accepted switch
            {
                BackupPolicyDeletionRequested success => success,
                BackupPolicyMissing error => error,
                BackupPolicyRevisionConflict error => error,
            };
            return result is BackupPolicyDeletionRequested ? transaction.Commit(result) : transaction.Abort(result);
        },
        ct);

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
        var current = await policies.Find(session, BackupsFilters<BackupPolicy>.ById(command.TenantId, command.Id))
            .SingleOrDefaultAsync(ct);
        if (current is null)
            return (new BackupPolicyMissing(), null);
        if (current.Revision != command.ExpectedRevision)
            return (new BackupPolicyRevisionConflict(), null);
        return (new BackupPolicyDeletionRequested(), await StopAsync(current, session, ct));
    }

    /// <summary>
    ///     Starts stopping a policy that the caller loaded in this session. Its archive and copies stay. Returns the
    ///     stopping policy, or <see langword="null" /> when an earlier request already stops it.
    /// </summary>
    internal async Task<BackupPolicy?> StopAsync(
        BackupPolicy current,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        if (current.Deleting)
            return null;

        var eventCore = EventCore.Create(current.TenantId);
        var retiring = current.BeginStopping(
            new BackupExecutionOrigin(eventCore.TraceId, eventCore.CorrelationId),
            clock.GetUtcNow().UtcDateTime);
        await policies.ReplaceOneAsync(
            session,
            BackupsFilters<BackupPolicy>.ById(current.TenantId, current.Id),
            retiring,
            cancellationToken: ct);
        await outbox(session, BackupPolicyNotifications.Changed(retiring), ct);
        return retiring;
    }
}
