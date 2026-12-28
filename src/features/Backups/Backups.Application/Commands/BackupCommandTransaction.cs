// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Driver;
using Pole.Features.Backups.Application.Mongo;
using Pole.Features.Backups.Domain;
using Pole.Features.Core.Multitenancy;

namespace Pole.Features.Backups.Application.Commands;

/// <summary>The resource that was authorized for the name in a command, and the versions its sender accepts.</summary>
internal sealed record BackupCommandTarget(
    string TenantId,
    string Kind,
    string Name,
    string Id,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions,
    AcceptedBackupVersion? Accepted = null
);

/// <summary>What a command stored, with the audit entry that describes it. An unchanged resource has none.</summary>
internal sealed record StoredBackupChange(
    IBackupConfigurationDocument Resource,
    ActorAuditEntry? AuditEntry
);

internal union BackupCommandStep(StoredBackupChange, BackupCommandError);

/// <summary>Runs one command on a destination or a policy in the transaction of the scope's actor.</summary>
internal sealed class BackupCommandTransaction(
    IActorCommandTransaction transaction
)
{
    /// <summary>
    ///     Loads the authorized resource and runs <paramref name="change" /> on it. It is found by the ID that was
    ///     authorized, never again by its name, because another resource can have that name by now.
    /// </summary>
    public Task<BackupCommandOutcome> ChangeAsync<T>(
        BackupCommandTarget target,
        IMongoCollection<T> documents,
        Func<T, IClientSessionHandle, CancellationToken, Task<BackupCommandStep>> change,
        CancellationToken cancellationToken)
        where T : class, IBackupConfigurationDocument => RunAsync(
        async (session, token) =>
        {
            var current = await documents.Find(session, BackupsFilters<T>.ById(target.TenantId, target.Id))
                .SingleOrDefaultAsync(token);
            if (current is null)
                return new BackupCommandError(new BackupNameNotFound(target.Kind, target.Name));
            if (target.ExpectedVersions?.Contains(new ResourceVersion(current.Id, current.Revision)) == false)
                return new BackupCommandError(new BackupRevisionChanged(current.Id));
            if (target.Accepted is { } accepted && accepted != new AcceptedBackupVersion(current.Id, current.Revision))
                return new BackupCommandError(new BackupUpdateConflict(current.Id));

            return await change(current, session, token);
        },
        cancellationToken);

    public Task<BackupCommandOutcome> RunAsync(
        Func<IClientSessionHandle, CancellationToken, Task<BackupCommandStep>> write,
        CancellationToken cancellationToken) => transaction.RunAsync<BackupCommandOutcome>(
        async (session, token) => await write(session, token) switch
        {
            StoredBackupChange stored => new ActorCommandWritten<BackupCommandOutcome>(
                new BackupSaved(stored.Resource.Id, stored.Resource.Revision, Changed: stored.AuditEntry is not null),
                new ActorMutation(stored.Resource.TenantId, stored.AuditEntry is { } entry ? [entry] : [])),
            BackupCommandError error => new ActorCommandRefused<BackupCommandOutcome>(error),
        },
        declined => new BackupCommandError(declined),
        cancellationToken);
}
