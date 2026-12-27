// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Driver;
using Pole.Features.Audit.Contracts;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Secrets.Application.Mongo;
using Pole.Features.Secrets.Domain;

namespace Pole.Features.Secrets.Application.Commands;

/// <summary>The Secret that was authorized for the name in a command, and the versions its sender accepts.</summary>
internal sealed record SecretCommandTarget(
    string TenantId,
    string Name,
    string SecretId,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions,
    AcceptedSecretVersion? Accepted = null
);

/// <summary>What a command stored, with the audit entries that describe it.</summary>
internal sealed record StoredSecretChange(
    Secret Secret,
    ActorAuditEntry? AuditEntry,
    bool Changed = true
);

internal union SecretCommandStep(StoredSecretChange, SecretCommandError);

/// <summary>Runs one command on a Secret in the transaction of the scope's actor.</summary>
internal sealed class SecretCommandTransaction(
    IMongoCollection<Secret> secrets,
    IActorCommandTransaction transaction
)
{
    /// <summary>
    ///     Loads the authorized Secret and runs <paramref name="change" /> on it. The Secret is found by the ID that was
    ///     authorized, never again by its name, because another Secret can have that name by now.
    /// </summary>
    public Task<SecretCommandOutcome> ChangeAsync(
        SecretCommandTarget target,
        Func<Secret, IClientSessionHandle, CancellationToken, Task<SecretCommandStep>> change,
        CancellationToken cancellationToken) => RunAsync(
        async (session, token) =>
        {
            var current = await secrets.Find(session, SecretFilters.Identity(target.TenantId, target.SecretId))
                .FirstOrDefaultAsync(token);
            if (current is null)
                return new SecretCommandError(new SecretNameNotFound(target.Name));
            if (target.ExpectedVersions?.Contains(new ResourceVersion(current.Id, current.Revision)) == false)
                return new SecretCommandError(new SecretRevisionChanged(current.Id));
            if (target.Accepted?.Matches(current) == false)
                return new SecretCommandError(new SecretUpdateConflict(current.Id));

            return await change(current, session, token);
        },
        cancellationToken);

    public Task<SecretCommandOutcome> RunAsync(
        Func<IClientSessionHandle, CancellationToken, Task<SecretCommandStep>> write,
        CancellationToken cancellationToken) => transaction.RunAsync<SecretCommandOutcome>(
        async (session, token) => await write(session, token) switch
        {
            StoredSecretChange stored => new ActorCommandWritten<SecretCommandOutcome>(
                new SecretSaved(stored.Secret.Id, stored.Secret.Revision, stored.Changed),
                new ActorMutation(
                    stored.Secret.TenantId,
                    stored.AuditEntry is { } entry ? [entry] : [],
                    ChangedWithoutEntry: stored.Changed)),
            SecretCommandError error => new ActorCommandRefused<SecretCommandOutcome>(error),
        },
        declined => new SecretCommandError(declined),
        cancellationToken);
}
