// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Audit.Contracts;

namespace Pole.Features.Audit.Application.Records;

/// <summary>Hands the scope's actor to the feature that owns this kind of actor.</summary>
internal sealed class ScopeActorTransaction(
    IActorContext actors,
    IEnumerable<IActorTransactionFactory> factories
) : IActorTransaction
{
    private IActorTransaction? transaction;

    public Task<EnterActorOutcome> EnterAsync(IClientSessionHandle session, CancellationToken cancellationToken) =>
        Transaction().EnterAsync(session, cancellationToken);

    public Task<CompleteActorOutcome> CompleteAsync(
        ActorMutation mutation,
        IClientSessionHandle session,
        CancellationToken cancellationToken) => Transaction().CompleteAsync(mutation, session, cancellationToken);

    private IActorTransaction Transaction() => transaction ??= factories.Select(factory => factory.Create(actors.Current))
            .OfType<IActorTransaction>()
            .SingleOrDefault() ??
        throw new InvalidOperationException(
            $"An actor of type {actors.Current.GetType().Name} cannot take part in a command's transaction.");
}
