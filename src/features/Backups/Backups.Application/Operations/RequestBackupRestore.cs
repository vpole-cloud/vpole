// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Backups.Application.Archives;
using Pole.Features.Backups.Application.Mongo;
using Pole.Features.Backups.Application.Providers;
using Pole.Features.Backups.Application.Reconciliation;
using Pole.Features.Backups.Contracts;
using Pole.Features.Backups.Domain;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Events.Abstractions;
using Pole.Features.Outbox.Contracts;
using Pole.Features.StorageProfiles.Contracts;

namespace Pole.Features.Backups.Application.Operations;

public sealed record RestoreArchiveCommand(
    string TenantId,
    string Key,
    string ArchiveId,
    BackupRestoreSelection Selection,
    string Name,
    int? StorageGiB,
    BackupRestoreProfileChoice Profiles,
    AuditActor Actor
);

public union RequestBackupRestoreOutcome(
    BackupOperation,
    BackupArchiveMissing,
    BackupCommandIdempotencyConflict,
    BackupRestoreNameInvalid,
    BackupRestoreStorageTooSmall,
    DeploymentTargetWorkloadAdmissionError,
    BackupRestoreProfileChoiceRequired,
    BackupRestoreComputeRuntimeClassUnsupported,
    ComputeProfileResolutionError,
    StorageProfileResolutionError,
    BackupRestoreCopyUnavailable,
    BackupRestoreTimeUnavailable,
    BackupRestoreTimeUnsupported,
    BackupSourceUnsupported,
    BackupCatalogCredentialUnavailable,
    BackupCatalogAccessDenied,
    BackupCatalogUnavailable,
    BackupCatalogUnreadable,
    BackupCatalogTimeout);

public sealed class RequestBackupRestore(
    IMongoCollection<BackupArchive> archives,
    IMongoCollection<BackupOperation> operations,
    BackupProviderCatalog providers,
    AdmitDeploymentTargetForWorkload admitTarget,
    CheckBackupRestoreProfiles checkProfiles,
    VerifyBackupRestoreTarget verify,
    MongoRunTransaction transactions,
    StoreOutboxWrites outbox,
    TimeProvider clock,
    BackupAuditTrail audit
)
{
    public async Task<RequestBackupRestoreOutcome> ExecuteAsync(RestoreArchiveCommand command, CancellationToken ct)
    {
        var key = BackupDispatchFilters.Idempotency(command.TenantId, BackupOperationKeys.Command(command.Key));
        var previous = await operations.Find(key).SingleOrDefaultAsync(ct);
        if (previous is not null)
            return Match(previous);
        var archive = await archives.Find(BackupsFilters<BackupArchive>.ById(command.TenantId, command.ArchiveId))
            .SingleOrDefaultAsync(ct);
        if (archive is null)
            return new BackupArchiveMissing();
        if (providers.Find(archive.ResourceType) is not { } provider)
            return new BackupSourceUnsupported();
        if (provider.ValidateRestoreName(command.Name) is BackupRestoreNameInvalid invalid)
            return invalid;
        if (command.StorageGiB is { } storage && storage < archive.StorageGiB)
            return new BackupRestoreStorageTooSmall();

        // A restore creates a new resource, so a pause refuses it here. Creating the resource repeats the check.
        if (await admitTarget(
                archive.Placement.DeploymentTargetId,
                ct) is DeploymentTargetWorkloadAdmissionError paused)
            return paused;

        var available = await checkProfiles.ExecuteAsync(archive, command.Profiles, command.StorageGiB, ct);
        return available switch
        {
            BackupRestoreProfiles profiles => await VerifyTargetAsync(profiles),
            BackupRestoreProfileChoiceRequired error => error,
            BackupRestoreComputeRuntimeClassUnsupported error => error,
            ComputeProfileResolutionError error => error,
            StorageProfileResolutionError error => error,
        };

        async Task<RequestBackupRestoreOutcome> VerifyTargetAsync(BackupRestoreProfiles profiles) =>
            await verify.ExecuteAsync(archive, command.Selection, ct) switch
            {
                BackupRestoreTargetAvailable => await PersistAsync(profiles),
                BackupRestoreCopyUnavailable error => error,
                BackupRestoreTimeUnavailable error => error,
                BackupRestoreTimeUnsupported error => error,
                BackupSourceUnsupported error => error,
                BackupCatalogCredentialUnavailable error => error,
                BackupCatalogAccessDenied error => error,
                BackupCatalogUnavailable error => error,
                BackupCatalogUnreadable error => error,
                BackupCatalogTimeout error => error,
            };

        async Task<RequestBackupRestoreOutcome> PersistAsync(BackupRestoreProfiles profiles)
        {
            var core = EventCore.Create(command.TenantId);
            var target = new BackupRestoreResource(
                ObjectId.GenerateNewId().ToString(),
                command.Name,
                command.StorageGiB,
                command.Profiles.ComputeProfileId,
                command.Profiles.StorageProfileId);
            var operation = BackupOperation.RequestRestore(
                ObjectId.GenerateNewId().ToString(),
                command.TenantId,
                archive.Placement.ResourceGroupId,
                BackupOperationKeys.Command(command.Key),
                archive.PolicyId,
                archive.Id,
                command.Selection,
                target,
                clock.GetUtcNow().UtcDateTime,
                new(core.TraceId, core.CorrelationId));
            try
            {
                return await transactions.InvokeOutcomeAsync<RequestBackupRestoreOutcome>(
                    async (transaction, token) =>
                    {
                        var fenced = await archives.UpdateOneAsync(
                            transaction.Session,
                            BackupsFilters<BackupArchive>.ById(command.TenantId, archive.Id),
                            Builders<BackupArchive>.Update.Inc(a => a.ReferenceFence, 1),
                            cancellationToken: token);
                        if (fenced.MatchedCount != 1)
                            return transaction.Abort(new RequestBackupRestoreOutcome(new BackupArchiveMissing()));

                        await operations.InsertOneAsync(transaction.Session, operation, cancellationToken: token);
                        await outbox(
                            transaction.Session,
                            [BackupWorkRequests.OperationChanged(operation), BackupWorkRequests.Operation(operation)],
                            token);
                        await audit.RestoreRequestedAsync(
                            archive,
                            command.Selection,
                            target,
                            profiles,
                            command.Actor,
                            transaction.Session,
                            token);
                        return transaction.Commit(new RequestBackupRestoreOutcome(operation));
                    },
                    ct);
            }
            catch (MongoWriteException error) when (MongoDuplicateKey.IsForIndex(
                                                        error,
                                                        BackupsIndexes.OperationKey,
                                                        BackupsCollections.Operations))
            {
                return Match(await operations.Find(key).SingleAsync(ct));
            }
        }

        RequestBackupRestoreOutcome Match(BackupOperation existing) =>
            BackupOperationIdempotency.Match(existing, command) switch
            {
                BackupOperation value => value,
                BackupCommandIdempotencyConflict error => error,
            };
    }
}
