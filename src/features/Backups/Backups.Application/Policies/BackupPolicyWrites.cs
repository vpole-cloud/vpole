// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Backups.Application.Archives;
using Pole.Features.Backups.Application.Configuration;
using Pole.Features.Backups.Application.Mongo;
using Pole.Features.Backups.Application.Providers;
using Pole.Features.Backups.Contracts;
using Pole.Features.Backups.Domain;
using Pole.Features.Events.Abstractions;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Outbox.Contracts;
using Pole.Scheduling;

namespace Pole.Features.Backups.Application.Policies;

public sealed record CreateBackupPolicyCommand(
    string TenantId,
    string Id,
    BackupPolicyInput Input,
    AuditActor Actor
);

public sealed record UpdateBackupPolicyCommand(
    string TenantId,
    string Id,
    long ExpectedRevision,
    BackupPolicyInput Input,
    AuditActor Actor
);

public sealed record BackupPolicyMissing;

public sealed record BackupPolicyRevisionConflict;

public sealed record BackupPolicyIdentityImmutable;

public sealed record BackupPolicyStopping;

public sealed record BackupPolicyGitOwned;

public sealed record BackupPolicyNameAlreadyExists;

public sealed record BackupPolicySourceAlreadyBound;

public sealed record BackupPolicyDestinationUnavailable;

/// <summary>A policy to store under an ID that its sender chose.</summary>
internal sealed record NewBackupPolicy(
    string TenantId,
    string Id,
    string Name,
    string ResourceType,
    string ResourceId,
    BackupPolicySettings Settings
);

/// <summary>What a policy can change after its creation. Its name and source are fixed.</summary>
internal sealed record BackupPolicySettings(
    string DestinationId,
    string Schedule,
    bool Suspended,
    int RetentionDays
);

/// <summary>A stored policy, with the audit entry that describes the change. An unchanged policy has none.</summary>
internal sealed record StoredBackupPolicy(
    BackupPolicy Policy,
    ActorAuditEntry? AuditEntry
);

public union CreateBackupPolicyWriteOutcome(
    BackupPolicy,
    BackupPolicyNameAlreadyExists,
    BackupPolicySourceAlreadyBound,
    BackupPolicyDestinationUnavailable,
    BackupSourceUnavailable,
    BackupSourceUnsupported,
    BackupSourcePlacementUnavailable,
    BackupSourceRevisionChanged,
    BackupDestinationPlacementUnavailable,
    BackupRetentionInvalid);

internal union StoreBackupPolicyOutcome(
    StoredBackupPolicy,
    BackupPolicyNameAlreadyExists,
    BackupPolicySourceAlreadyBound,
    BackupPolicyDestinationUnavailable,
    BackupSourceUnavailable,
    BackupSourceUnsupported,
    BackupSourcePlacementUnavailable,
    BackupSourceRevisionChanged,
    BackupDestinationPlacementUnavailable,
    BackupRetentionInvalid);

internal union ReconfigureBackupPolicyOutcome(
    StoredBackupPolicy,
    BackupPolicyStopping,
    BackupPolicyDestinationUnavailable,
    BackupSourceUnavailable,
    BackupSourceUnsupported,
    BackupSourcePlacementUnavailable,
    BackupSourceRevisionChanged,
    BackupDestinationPlacementUnavailable,
    BackupRetentionInvalid);

public union UpdateManualBackupPolicyOutcome(
    BackupPolicy,
    BackupPolicyMissing,
    BackupPolicyRevisionConflict,
    BackupPolicyIdentityImmutable,
    BackupPolicyStopping,
    BackupPolicyGitOwned,
    BackupPolicyDestinationUnavailable,
    BackupSourceUnavailable,
    BackupSourceUnsupported,
    BackupSourcePlacementUnavailable,
    BackupSourceRevisionChanged,
    BackupDestinationPlacementUnavailable,
    BackupRetentionInvalid);

public sealed class BackupPolicyWrites(
    IMongoCollection<BackupPolicy> policies,
    IMongoCollection<BackupDestination> destinations,
    BackupProviderCatalog providers,
    CreateBackupArchive createArchive,
    RetireBackupArchive retireArchive,
    MongoRunTransaction transactions,
    IGitOpsMutations git,
    StoreOutboxWrites outbox,
    TimeProvider clock,
    BackupAuditTrail audit
)
{
    public Task<CreateBackupPolicyWriteOutcome> CreateAsync(CreateBackupPolicyCommand command, CancellationToken ct) =>
        transactions.InvokeOutcomeAsync<CreateBackupPolicyWriteOutcome>(
            async (transaction, token) =>
            {
                var stored = await StoreAsync(
                    new(
                        command.TenantId,
                        command.Id,
                        command.Input.Name,
                        command.Input.ResourceType,
                        command.Input.ResourceId,
                        Settings(command.Input)),
                    transaction.Session,
                    token);
                CreateBackupPolicyWriteOutcome result = stored switch
                {
                    StoredBackupPolicy created => created.Policy,
                    BackupPolicyNameAlreadyExists error => error,
                    BackupPolicySourceAlreadyBound error => error,
                    BackupPolicyDestinationUnavailable error => error,
                    BackupSourceUnavailable error => error,
                    BackupSourceUnsupported error => error,
                    BackupSourcePlacementUnavailable error => error,
                    BackupSourceRevisionChanged error => error,
                    BackupDestinationPlacementUnavailable error => error,
                    BackupRetentionInvalid error => error,
                };
                await RecordAsync(stored.Value as StoredBackupPolicy, command.Actor, transaction.Session, token);
                return result is BackupPolicy ? transaction.Commit(result) : transaction.Abort(result);
            },
            ct);

    public Task<UpdateManualBackupPolicyOutcome> UpdateAsync(UpdateBackupPolicyCommand command, CancellationToken ct) =>
        transactions.InvokeOutcomeAsync<UpdateManualBackupPolicyOutcome>(
            async (transaction, token) =>
            {
                if (!await git.AuthorizeAsync(
                        new(command.TenantId, BackupDeclarationKinds.Policy, command.Id),
                        transaction.Session,
                        token))
                    return transaction.Abort(new UpdateManualBackupPolicyOutcome(new BackupPolicyGitOwned()));

                var current = await policies.Find(
                        transaction.Session,
                        BackupsFilters<BackupPolicy>.ById(command.TenantId, command.Id))
                    .SingleOrDefaultAsync(token);
                var input = command.Input;
                if (current is null)
                    return transaction.Abort(new UpdateManualBackupPolicyOutcome(new BackupPolicyMissing()));
                if (current.Revision != command.ExpectedRevision)
                    return transaction.Abort(new UpdateManualBackupPolicyOutcome(new BackupPolicyRevisionConflict()));
                if (!current.Deleting && (current.Name != input.Name || current.ResourceType != input.ResourceType ||
                        current.ResourceId != input.ResourceId))
                    return transaction.Abort(new UpdateManualBackupPolicyOutcome(new BackupPolicyIdentityImmutable()));

                var stored = await ReconfigureAsync(current, Settings(input), transaction.Session, token);
                UpdateManualBackupPolicyOutcome result = stored switch
                {
                    StoredBackupPolicy updated => updated.Policy,
                    BackupPolicyStopping error => error,
                    BackupPolicyDestinationUnavailable error => error,
                    BackupSourceUnavailable error => error,
                    BackupSourceUnsupported error => error,
                    BackupSourcePlacementUnavailable error => error,
                    BackupSourceRevisionChanged error => error,
                    BackupDestinationPlacementUnavailable error => error,
                    BackupRetentionInvalid error => error,
                };
                await RecordAsync(stored.Value as StoredBackupPolicy, command.Actor, transaction.Session, token);
                return result is BackupPolicy ? transaction.Commit(result) : transaction.Abort(result);
            },
            ct);

    private Task RecordAsync(
        StoredBackupPolicy? stored,
        AuditActor actor,
        IClientSessionHandle session,
        CancellationToken ct) => stored is { AuditEntry: { } entry }
        ? audit.AppendAsync(stored.Policy.TenantId, entry, actor, session, ct)
        : Task.CompletedTask;

    /// <summary>
    ///     Stores a policy with its first archive in the caller's transaction, which must abort on every refusal.
    /// </summary>
    internal async Task<StoreBackupPolicyOutcome> StoreAsync(
        NewBackupPolicy created,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        var provider = providers.Find(created.ResourceType);
        if (provider is null)
            return new BackupSourceUnsupported();

        var schedule = Schedule(created.Settings);
        if (provider.ValidateSchedule(schedule) is BackupRetentionInvalid invalid)
            return invalid;

        var destination = await FenceDestinationAsync(created.TenantId, created.Settings.DestinationId, session, ct);
        if (destination is null)
            return new BackupPolicyDestinationUnavailable();

        var core = EventCore.Create(created.TenantId);
        var origin = new BackupExecutionOrigin(core.TraceId, core.CorrelationId);
        var archiveResult = await createArchive.CreateAsync(
            new(created.TenantId, created.Id, created.ResourceType, created.ResourceId, destination, origin),
            session,
            ct);
        return archiveResult switch
        {
            BackupArchive archive => await PersistAsync(archive),
            BackupSourceUnavailable error => error,
            BackupSourceUnsupported error => error,
            BackupSourcePlacementUnavailable error => error,
            BackupSourceRevisionChanged error => error,
            BackupDestinationPlacementUnavailable error => error,
        };

        async Task<StoreBackupPolicyOutcome> PersistAsync(BackupArchive archive)
        {
            // The archive verified that the source is registered in the destination's group.
            var policy = BackupPolicyFactory.Create(
                created.Id,
                created.TenantId,
                destination.ResourceGroupId,
                created.Name,
                created.ResourceType,
                created.ResourceId,
                destination.Id,
                archive.Id,
                schedule.CronUtc,
                schedule.Suspended,
                schedule.RetentionDays,
                origin,
                clock.GetUtcNow().UtcDateTime);
            try
            {
                await policies.InsertOneAsync(session, policy, cancellationToken: ct);
            }
            catch (MongoWriteException exception) when (MongoDuplicateKey.IsForIndex(
                                                            exception,
                                                            BackupsIndexes.PolicyName,
                                                            BackupsCollections.Policies))
            {
                return new BackupPolicyNameAlreadyExists();
            }
            catch (MongoWriteException exception) when (MongoDuplicateKey.IsForIndex(
                                                            exception,
                                                            BackupsIndexes.PolicySource,
                                                            BackupsCollections.Policies))
            {
                return new BackupPolicySourceAlreadyBound();
            }

            await outbox(session, BackupPolicyNotifications.Changed(policy), ct);
            return new StoredBackupPolicy(policy, BackupAudit.PolicyCreatedEntry(policy, archive, destination));
        }
    }

    /// <summary>
    ///     Changes the settings of a policy that the caller loaded in this session. Another destination starts a new
    ///     archive; the old archive retires with its copies. The caller must abort on every refusal.
    /// </summary>
    internal async Task<ReconfigureBackupPolicyOutcome> ReconfigureAsync(
        BackupPolicy current,
        BackupPolicySettings settings,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        if (current.Deleting)
            return new BackupPolicyStopping();

        var provider = providers.Find(current.ResourceType);
        if (provider is null)
            return new BackupSourceUnsupported();
        var schedule = Schedule(settings);
        if (provider.ValidateSchedule(schedule) is BackupRetentionInvalid invalid)
            return invalid;
        if (current.DestinationId == settings.DestinationId && current.Schedule == schedule.CronUtc &&
            current.Suspended == schedule.Suspended && current.RetentionDays == schedule.RetentionDays)
            return new StoredBackupPolicy(current, null);

        var core = EventCore.Create(current.TenantId);
        var origin = new BackupExecutionOrigin(core.TraceId, core.CorrelationId);
        var destination = await FenceDestinationAsync(current.TenantId, settings.DestinationId, session, ct);
        if (destination is null)
            return new BackupPolicyDestinationUnavailable();
        if (current.DestinationId == destination.Id)
            return await PersistAsync(current.ArchiveId);

        var archiveResult = await createArchive.CreateAsync(
            new(current.TenantId, current.Id, current.ResourceType, current.ResourceId, destination, origin),
            session,
            ct);
        return archiveResult switch
        {
            BackupArchive archive => await RetireAndPersistAsync(archive),
            BackupSourceUnavailable error => error,
            BackupSourceUnsupported error => error,
            BackupSourcePlacementUnavailable error => error,
            BackupSourceRevisionChanged error => error,
            BackupDestinationPlacementUnavailable error => error,
        };

        async Task<ReconfigureBackupPolicyOutcome> RetireAndPersistAsync(BackupArchive archive)
        {
            await retireArchive.ExecuteAsync(new RetireReplacedBackupArchive(current, archive), session, ct);
            return await PersistAsync(archive.Id);
        }

        async Task<ReconfigureBackupPolicyOutcome> PersistAsync(string archiveId)
        {
            var policy = current.Reconfigure(
                destination.Id,
                archiveId,
                schedule.CronUtc,
                schedule.Suspended,
                schedule.RetentionDays,
                origin,
                clock.GetUtcNow().UtcDateTime);
            await policies.ReplaceOneAsync(
                session,
                BackupsFilters<BackupPolicy>.ById(current.TenantId, current.Id),
                policy,
                cancellationToken: ct);
            await outbox(session, BackupPolicyNotifications.Changed(policy), ct);
            return new StoredBackupPolicy(
                policy,
                await audit.PolicyUpdatedAsync(current, policy, destination, session, ct));
        }
    }

    private async Task<BackupDestination?> FenceDestinationAsync(
        string tenantId,
        string destinationId,
        IClientSessionHandle session,
        CancellationToken ct) => await destinations.FindOneAndUpdateAsync(
        session,
        BackupsFilters<BackupDestination>.ById(tenantId, destinationId),
        Builders<BackupDestination>.Update.Inc(destination => destination.ReferenceFence, 1),
        cancellationToken: ct);

    private static BackupPolicySettings Settings(BackupPolicyInput input) => new(
        input.DestinationId,
        input.Schedule,
        input.Suspended,
        input.RetentionDays);

    private static BackupSchedule Schedule(BackupPolicySettings settings) => new(
        UtcCronSchedule.Parse(settings.Schedule).Expression,
        settings.Suspended,
        settings.RetentionDays);
}
