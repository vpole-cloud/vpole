// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Secrets.Application.Values;
using Pole.Features.Secrets.Domain;
using Pole.Features.Secrets.Events;

namespace Pole.Features.Secrets.Application.Secrets;

internal union CreateStoredSecretOutcome(
    Secret,
    SecretNameAlreadyExists,
    SecretScopeUnavailable,
    SecretRegistrationUnavailable);

/// <summary>Stores a new Secret, with its first values when it has any, in the caller's transaction.</summary>
internal sealed class SecretCreation(
    IMongoCollection<Secret> secrets,
    IMongoCollection<SecretVersion> versions,
    AdmitResourceScopeReference admitScope,
    IResourceRegistrar registrar,
    StoreSecretChange publish
)
{
    public async Task<CreateStoredSecretOutcome> CreateAsync(
        Secret secret,
        SecretVersion? version,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (await admitScope(
                new AdmitResourceScopeReferenceRequest(
                    TenantId: secret.TenantId,
                    ResourceGroupId: secret.ResourceGroupId,
                    IsolationScopeId: secret.IsolationScopeId,
                    Consumer: null),
                session: session,
                cancellationToken: cancellationToken) is ResourceScopeReferenceUnavailable)
            return new SecretScopeUnavailable();
        if (await registrar.RegisterAsync(
                new RegisterResourceRequest(
                    TenantId: secret.TenantId,
                    ResourceGroupId: secret.ResourceGroupId,
                    Resource: new ResourceRegistrationDescriptor(SecretResource.Type, secret.Id, secret.Name)),
                session: session,
                cancellationToken: cancellationToken) is ResourceRegistrationMutationError)
            return new SecretRegistrationUnavailable();

        try
        {
            await secrets.InsertOneAsync(session, secret, cancellationToken: cancellationToken);
        }
        catch (MongoWriteException exception) when (exception.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            return new SecretNameAlreadyExists();
        }

        if (version is not null)
            await versions.InsertOneAsync(session, version, cancellationToken: cancellationToken);
        await publish(session, secret, new SecretCreated(), cancellationToken);
        return secret;
    }
}
