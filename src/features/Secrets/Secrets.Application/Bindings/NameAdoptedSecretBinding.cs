// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Secrets.Application.Mongo;
using Pole.Features.Secrets.Domain;
using Pole.Features.Secrets.Events;

namespace Pole.Features.Secrets.Application.Bindings;

public sealed record NameAdoptedSecretBindingRequest(
    string TenantId,
    string SecretId,
    string BindingId,
    string Name
);

public sealed record SecretBindingNamed;

public union NameAdoptedSecretBindingOutcome(SecretBindingNamed, SecretBindingNameTaken);

/// <summary>
///     Gives a binding with a generated name the one from the manifest that adopts it. It is a step of the adoption, which
///     owns the transaction and has checked and fenced the binding, and not a command: nobody else can name a binding.
/// </summary>
public delegate Task<NameAdoptedSecretBindingOutcome> NameAdoptedSecretBinding(
    NameAdoptedSecretBindingRequest request,
    IClientSessionHandle session,
    CancellationToken cancellationToken);

internal sealed class MongoNameAdoptedSecretBinding(
    IMongoCollection<Secret> secrets,
    SecretBindingWrites writes,
    TimeProvider clock
)
{
    public async Task<NameAdoptedSecretBindingOutcome> InvokeAsync(
        NameAdoptedSecretBindingRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var current = await secrets.Find(session, SecretFilters.Identity(request.TenantId, request.SecretId))
            .SingleAsync(cancellationToken);
        if (current.Bindings.Single(binding => binding.Id == request.BindingId).Name == request.Name)
            return new SecretBindingNamed();
        if (await secrets.Find(session, SecretFilters.DeclarationBindingName(request.TenantId, request.Name))
                .AnyAsync(cancellationToken))
            return new SecretBindingNameTaken(request.Name);

        var named = current.NameBinding(request.BindingId, request.Name, clock.GetUtcNow().UtcDateTime);
        await writes.StoreAsync(named, new SecretBindingAdded(request.BindingId), session, cancellationToken);
        return new SecretBindingNamed();
    }
}
