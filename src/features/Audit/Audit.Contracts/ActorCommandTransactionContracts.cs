// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Actors;

namespace Pole.Features.Audit.Contracts;

/// <summary>The command wrote its changes. The actor still has to record <paramref name="Mutation" />.</summary>
public sealed record ActorCommandWritten<TOutcome>(
    TOutcome Outcome,
    ActorMutation Mutation
);

/// <summary>The command cannot continue, so nothing it wrote may stay.</summary>
public sealed record ActorCommandRefused<TOutcome>(
    TOutcome Outcome
);

public union ActorCommandStep<TOutcome>(ActorCommandWritten<TOutcome>, ActorCommandRefused<TOutcome>);

/// <summary>
///     The transaction of a command that REST and GitOps share: the actor enters, the command writes and the actor
///     completes. It is the scope's own transaction or the one that the scope joined. A refusal at any point, also by
///     the actor, aborts all of it.
/// </summary>
public interface IActorCommandTransaction
{
    /// <param name="write">Writes in the given session. It can run more than once, as MongoDB repeats transactions.</param>
    /// <param name="declined">Turns the refusal of an actor into the command's own outcome.</param>
    /// <param name="cancellationToken">Cancels the transaction.</param>
    Task<TOutcome> RunAsync<TOutcome>(
        Func<IClientSessionHandle, CancellationToken, Task<ActorCommandStep<TOutcome>>> write,
        Func<ActorDeclined, TOutcome> declined,
        CancellationToken cancellationToken)
        where TOutcome : notnull;
}
