// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Backups.Application.Common;
using Pole.Features.Backups.Application.Configuration;
using Pole.Features.Backups.Application.Mongo;
using Pole.Features.Backups.Domain;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Outbox.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Secrets.Contracts;

namespace Pole.Features.Backups.Application.Destinations;

public sealed record CreateBackupDestinationCommand(
    string TenantId,
    string Id,
    BackupDestinationInput Input,
    AuditActor Actor
);

public sealed record UpdateBackupDestinationCommand(
    string TenantId,
    string Id,
    long ExpectedRevision,
    BackupDestinationInput Input
);

/// <summary>A destination to store under an ID that its sender chose.</summary>
internal sealed record NewBackupDestination(
    string TenantId,
    string Id,
    string Name,
    string ResourceGroupId,
    string IsolationScopeId,
    BackupStorage Storage
);

/// <summary>
///     Whether the creation also binds the credential keys, or a declaration of its own does that afterwards.
/// </summary>
internal enum BackupCredentialGrantPolicy { GrantSelectedKeys, DeclaredSeparately }

public sealed record BackupDestinationMissing;

public sealed record BackupDestinationRevisionConflict;

public sealed record BackupDestinationIdentityImmutable;

public sealed record BackupDestinationGitOwned;

public sealed record BackupDestinationNameAlreadyExists;

public sealed record BackupDestinationScopeUnavailable;

public sealed record BackupDestinationRegistrationConflict;

public sealed record BackupDestinationCredentialGrantDenied;

/// <summary>The credential Secret has no value for these keys. It names the keys and never a value.</summary>
public sealed record BackupCredentialKeysMissing(
    ImmutableArray<string> Keys
);

internal union StoreBackupDestinationOutcome(
    BackupDestination,
    BackupDestinationNameAlreadyExists,
    BackupDestinationScopeUnavailable,
    BackupDestinationRegistrationConflict,
    BackupDestinationCredentialGrantDenied,
    BackupCredentialKeysMissing);

public union CreateBackupDestinationWriteOutcome(
    BackupDestination,
    BackupDestinationNameAlreadyExists,
    BackupDestinationScopeUnavailable,
    BackupDestinationRegistrationConflict,
    BackupDestinationCredentialGrantDenied);

public union UpdateManualBackupDestinationOutcome(
    BackupDestination,
    BackupDestinationMissing,
    BackupDestinationRevisionConflict,
    BackupDestinationIdentityImmutable,
    BackupDestinationGitOwned);

public sealed class BackupDestinationWrites(
    IMongoCollection<BackupDestination> destinations,
    MongoRunTransaction transactions,
    IGitOpsMutations git,
    AdmitResourceScopeReference admitScope,
    IResourceRegistrar registrar,
    GrantConsumerSecretAccess grant,
    StoreOutboxWrites outbox,
    BackupAuditTrail audit
)
{
    public Task<CreateBackupDestinationWriteOutcome> CreateAsync(
        CreateBackupDestinationCommand command,
        CancellationToken ct) => transactions.InvokeOutcomeAsync<CreateBackupDestinationWriteOutcome>(
        async (transaction, token) =>
        {
            var stored = await StoreAsync(
                new(
                    command.TenantId,
                    command.Id,
                    command.Input.Name,
                    command.Input.ResourceGroupId,
                    command.Input.IsolationScopeId,
                    command.Input.Storage()),
                BackupCredentialGrantPolicy.GrantSelectedKeys,
                transaction.Session,
                token);
            CreateBackupDestinationWriteOutcome result = stored switch
            {
                BackupDestination destination => destination,
                BackupDestinationNameAlreadyExists error => error,
                BackupDestinationScopeUnavailable error => error,
                BackupDestinationRegistrationConflict error => error,
                BackupDestinationCredentialGrantDenied error => error,
                BackupCredentialKeysMissing => new BackupDestinationCredentialGrantDenied(),
            };
            if (result is not BackupDestination created)
                return transaction.Abort(result);

            await audit.AppendAsync(
                created.TenantId,
                BackupAudit.DestinationCreatedEntry(created),
                command.Actor,
                transaction.Session,
                token);
            return transaction.Commit(result);
        },
        ct);

    public Task<UpdateManualBackupDestinationOutcome> UpdateAsync(
        UpdateBackupDestinationCommand command,
        CancellationToken ct) => transactions.InvokeOutcomeAsync<UpdateManualBackupDestinationOutcome>(
        async (transaction, token) =>
        {
            if (!await git.AuthorizeAsync(
                    new(command.TenantId, BackupDeclarationKinds.Destination, command.Id),
                    transaction.Session,
                    token))
                return transaction.Abort(new UpdateManualBackupDestinationOutcome(new BackupDestinationGitOwned()));

            var current = await destinations.Find(
                    transaction.Session,
                    BackupsFilters<BackupDestination>.ById(command.TenantId, command.Id))
                .SingleOrDefaultAsync(token);
            UpdateManualBackupDestinationOutcome result = current switch
            {
                null => new BackupDestinationMissing(),
                _ when current.Revision != command.ExpectedRevision => new BackupDestinationRevisionConflict(),
                _ when current.Storage != command.Input.Storage() ||
                    current.ResourceGroupId != command.Input.ResourceGroupId ||
                    current.IsolationScopeId != command.Input.IsolationScopeId ||
                    current.Name != command.Input.Name => new BackupDestinationIdentityImmutable(),
                _ => current,
            };
            return result is BackupDestination ? transaction.Commit(result) : transaction.Abort(result);
        },
        ct);

    /// <summary>
    ///     Stores a destination in the caller's transaction, which also records it in the audit log and must abort on every
    ///     refusal.
    /// </summary>
    internal async Task<StoreBackupDestinationOutcome> StoreAsync(
        NewBackupDestination created,
        BackupCredentialGrantPolicy credentialGrant,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        if (await admitScope(
                new(created.TenantId, created.ResourceGroupId, created.IsolationScopeId, null),
                session,
                ct) is ResourceScopeReferenceUnavailable)
            return new BackupDestinationScopeUnavailable();

        var destination = BackupDestination.Create(
            created.Id,
            created.TenantId,
            created.Name,
            created.ResourceGroupId,
            created.IsolationScopeId,
            created.Storage);
        if (await registrar.RegisterAsync(
                new(
                    created.TenantId,
                    created.ResourceGroupId,
                    new(BackupResourceTypes.Destination, created.Id, created.Name)),
                session,
                ct) is not RegisteredResource)
            return new BackupDestinationRegistrationConflict();

        var grantKeys = credentialGrant switch
        {
            BackupCredentialGrantPolicy.GrantSelectedKeys => true,
            BackupCredentialGrantPolicy.DeclaredSeparately => false,
            _ => throw new ArgumentOutOfRangeException(nameof(credentialGrant)),
        };
        if (!grantKeys)
            return await InsertAsync(destination, session, ct);

        var granted = await grant(
            new(
                created.TenantId,
                created.ResourceGroupId,
                created.IsolationScopeId,
                BackupResourceTypes.Destination,
                created.Id,
                created.Storage.CredentialSecretId,
                [created.Storage.AccessKeyIdKey, created.Storage.SecretAccessKeyKey]),
            session,
            ct);
        return granted switch
        {
            ConsumerSecretAccessGranted => await InsertAsync(destination, session, ct),
            ConsumerSecretKeysMissing missing => new BackupCredentialKeysMissing(missing.Keys),
            ConsumerSecretAccessDenied => new BackupDestinationCredentialGrantDenied(),
        };
    }

    private async Task<StoreBackupDestinationOutcome> InsertAsync(
        BackupDestination destination,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        try
        {
            await destinations.InsertOneAsync(session, destination, cancellationToken: ct);
        }
        catch (MongoWriteException error) when (MongoDuplicateKey.IsForIndex(
                                                    error,
                                                    BackupsIndexes.DestinationName,
                                                    BackupsCollections.Destinations))
        {
            return new BackupDestinationNameAlreadyExists();
        }

        await outbox(session, [BackupConfigurationNotifications.DestinationChanged(destination)], ct);
        return destination;
    }
}
