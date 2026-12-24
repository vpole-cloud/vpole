// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Actors;
using Pole.Database;
using Pole.Features.Audit.Contracts;

namespace Pole.Features.Audit.Application.Records;

internal sealed class ActorCommandTransaction(
    CommandTransactions transactions,
    IActorTransaction actor
) : IActorCommandTransaction
{
    public Task<TOutcome> RunAsync<TOutcome>(
        Func<IClientSessionHandle, CancellationToken, Task<ActorCommandStep<TOutcome>>> write,
        Func<ActorDeclined, TOutcome> declined,
        CancellationToken cancellationToken)
        where TOutcome : notnull => transactions.InvokeOutcomeAsync<TOutcome>(
        async (tx, token) =>
        {
            if (await actor.EnterAsync(tx.Session, token) is ActorDeclined notEntered)
                return tx.Abort(declined(notEntered));

            var step = await write(tx.Session, token);
            if (step is ActorCommandRefused<TOutcome> refused)
                return tx.Abort(refused.Outcome);
            var written = (ActorCommandWritten<TOutcome>)step.Value;

            return await actor.CompleteAsync(written.Mutation, tx.Session, token) is ActorDeclined notCompleted
                ? tx.Abort(declined(notCompleted))
                : tx.Commit(written.Outcome);
        },
        cancellationToken);
}
