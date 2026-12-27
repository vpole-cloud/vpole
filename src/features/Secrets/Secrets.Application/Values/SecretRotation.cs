// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Secrets.Application.Mongo;
using Pole.Features.Secrets.Domain;
using Pole.Features.Secrets.Events;

namespace Pole.Features.Secrets.Application.Values;

internal union StoreSecretValuesOutcome(
    Secret,
    SecretManagedByProvider,
    SecretKeysInUse,
    SecretDeclaredKeysRequired,
    SecretEncryptionFailed);

/// <summary>Stores new values of a Secret as its next version, in the caller's transaction.</summary>
internal sealed class SecretRotation(
    IMongoCollection<Secret> secrets,
    IMongoCollection<SecretVersion> versions,
    IGitOpsMutations git,
    EncryptSecretVersion encrypt,
    StoreSecretChange publish,
    TimeProvider clock
)
{
    public async Task<StoreSecretValuesOutcome> StoreAsync(
        Secret current,
        SecretValues values,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (current.Management is ProviderManagedSecret)
            return new SecretManagedByProvider();
        if (current.KeysInUseWithout(values.Keys) is { IsEmpty: false } uses)
            return new SecretKeysInUse(uses);
        // Only a user supplies values, so an owned Secret here is one that a repository declares.
        var declaredInGit = !await git.AuthorizeAsync(
            new AuthorizeGitResourceMutationRequest(current.TenantId, "Secret", current.Id),
            session,
            cancellationToken);
        if (declaredInGit && !current.KeyNames.ToHashSet(StringComparer.Ordinal).SetEquals(values.Keys))
            return new SecretDeclaredKeysRequired();

        var rotated = current.Rotate(values.Keys, clock.GetUtcNow().UtcDateTime);
        if (await encrypt(rotated, values, cancellationToken) is not SecretVersion version)
            return new SecretEncryptionFailed();

        // Acquire the aggregate write conflict before the immutable version insert. A competing
        // rotation retries its snapshot and returns a version conflict, never a duplicate-key 5xx.
        await secrets.ReplaceOneAsync(
            session,
            SecretFilters.Identity(current.TenantId, current.Id),
            rotated,
            cancellationToken: cancellationToken);
        await versions.InsertOneAsync(session, version, cancellationToken: cancellationToken);
        await publish(session, rotated, new SecretRotated(), cancellationToken);
        return rotated;
    }
}
