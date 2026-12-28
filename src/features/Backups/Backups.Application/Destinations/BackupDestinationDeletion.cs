// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Backups.Application.Common;
using Pole.Features.Backups.Application.Mongo;
using Pole.Features.Backups.Domain;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Outbox.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;

namespace Pole.Features.Backups.Application.Destinations;

public sealed record DeleteBackupDestinationCommand(
    string TenantId,
    string Id,
    long ExpectedRevision,
    AuditActor Actor
);

public sealed record BackupDestinationDeleted;

public sealed record BackupDestinationInUse;

public sealed record BackupDestinationCleanupPending;

internal union RemoveBackupDestinationOutcome(
    BackupDestinationDeleted,
    BackupDestinationInUse,
    BackupDestinationCleanupPending,
    BackupDestinationRegistrationConflict);

public union DeleteManualBackupDestinationOutcome(
    BackupDestinationDeleted,
    BackupDestinationMissing,
    BackupDestinationRevisionConflict,
    BackupDestinationInUse,
    BackupDestinationCleanupPending,
    BackupDestinationRegistrationConflict,
    BackupDestinationGitOwned);

public sealed class BackupDestinationDeletion(
    IMongoCollection<BackupDestination> destinations,
    IMongoCollection<BackupArchive> archives,
    MongoRunTransaction transactions,
    IGitOpsMutations git,
    StoreOutboxWrites outbox,
    IResourceRegistrar registrar,
    GetResourceDeploymentFinalizationReadiness readiness,
    PurgeDeletedResourceDeployments purge,
    BackupAuditTrail audit
)
{
    public Task<DeleteManualBackupDestinationOutcome> ExecuteAsync(
        DeleteBackupDestinationCommand command,
        CancellationToken ct) => transactions.InvokeOutcomeAsync<DeleteManualBackupDestinationOutcome>(
        async (transaction, token) =>
        {
            if (!await git.AuthorizeAsync(
                    new(command.TenantId, BackupDeclarationKinds.Destination, command.Id),
                    transaction.Session,
                    token))
                return transaction.Abort(new DeleteManualBackupDestinationOutcome(new BackupDestinationGitOwned()));

            var current = await destinations.Find(
                    transaction.Session,
                    BackupsFilters<BackupDestination>.ById(command.TenantId, command.Id))
                .SingleOrDefaultAsync(token);
            if (current is null)
                return transaction.Abort(new DeleteManualBackupDestinationOutcome(new BackupDestinationMissing()));
            if (current.Revision != command.ExpectedRevision)
                return transaction.Abort(
                    new DeleteManualBackupDestinationOutcome(new BackupDestinationRevisionConflict()));

            var removed = await RemoveAsync(current, transaction.Session, token);
            DeleteManualBackupDestinationOutcome result = removed switch
            {
                BackupDestinationDeleted success => success,
                BackupDestinationInUse error => error,
                BackupDestinationCleanupPending error => error,
                BackupDestinationRegistrationConflict error => error,
            };
            if (result is not BackupDestinationDeleted)
                return transaction.Abort(result);

            await audit.AppendAsync(
                current.TenantId,
                BackupAudit.DestinationDeletedEntry(current),
                command.Actor,
                transaction.Session,
                token);
            return transaction.Commit(result);
        },
        ct);

    /// <summary>
    ///     Removes a destination that the caller loaded in this session. No archive may refer to it, not even an old one:
    ///     the copies would lose the storage that restores them. The files in the bucket stay.
    /// </summary>
    internal async Task<RemoveBackupDestinationOutcome> RemoveAsync(
        BackupDestination current,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        if (await archives.Find(session, BackupDispatchFilters.DestinationArchives(current.TenantId, current.Id))
                .AnyAsync(ct))
            return new BackupDestinationInUse();

        var state = await readiness(new(current.TenantId, BackupResourceTypes.Destination, current.Id), session, ct);
        switch (state)
        {
            case ResourceDeploymentFinalizationReadiness.Waiting:
                return new BackupDestinationCleanupPending();
            case ResourceDeploymentFinalizationReadiness.Ready:
                if (await purge(
                        new(current.TenantId, BackupResourceTypes.Destination, current.Id),
                        session,
                        ct) is ResourceDeploymentFinalizationConflict)
                    return new BackupDestinationCleanupPending();
                break;
            case ResourceDeploymentFinalizationReadiness.Missing:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(state));
        }

        if (await registrar.UnregisterAsync(
                new(current.TenantId, current.ResourceGroupId, BackupResourceTypes.Destination, current.Id),
                session,
                ct) is not ResourceUnregistered)
            return new BackupDestinationRegistrationConflict();

        await destinations.DeleteOneAsync(
            session,
            BackupsFilters<BackupDestination>.ById(current.TenantId, current.Id),
            cancellationToken: ct);
        await outbox(session, [BackupConfigurationNotifications.DestinationRemoved(current)], ct);
        return new BackupDestinationDeleted();
    }
}
