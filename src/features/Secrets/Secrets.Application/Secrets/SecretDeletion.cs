// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Secrets.Application.Mongo;
using Pole.Features.Secrets.Application.Values;
using Pole.Features.Secrets.Domain;
using Pole.Features.Secrets.Events;

namespace Pole.Features.Secrets.Application.Secrets;

internal sealed record StoredSecretDeleted;

internal union DeleteSecretDocumentsOutcome(
    StoredSecretDeleted,
    SecretBindingsRemain,
    SecretRegistrationUnavailable);

/// <summary>Deletes a Secret with every stored version of its values, in the caller's transaction.</summary>
internal sealed class SecretDeletion(
    IMongoCollection<Secret> secrets,
    IMongoCollection<SecretVersion> versions,
    IResourceRegistrar registrar,
    StoreSecretChange publish
)
{
    public async Task<DeleteSecretDocumentsOutcome> DeleteAsync(
        Secret current,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (current.Bindings.Length != 0)
            return new SecretBindingsRemain();
        if (await registrar.UnregisterAsync(
                new UnregisterResourceRequest(
                    current.TenantId,
                    current.ResourceGroupId,
                    SecretResource.Type,
                    current.Id),
                session,
                cancellationToken) is ResourceRegistrationMutationError)
            return new SecretRegistrationUnavailable();

        await secrets.DeleteOneAsync(
            session,
            SecretFilters.Identity(current.TenantId, current.Id),
            cancellationToken: cancellationToken);
        await versions.DeleteManyAsync(
            session,
            SecretFilters.Versions(current.TenantId, current.Id),
            cancellationToken: cancellationToken);
        await publish(
            session,
            current with { Revision = checked(current.Revision + 1) },
            new SecretDeletedChange(),
            cancellationToken);
        return new StoredSecretDeleted();
    }
}
