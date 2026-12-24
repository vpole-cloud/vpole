// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Actors;
using Pole.Database;
using Pole.Features.Quotas.Contracts;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Domain;

namespace Pole.Features.RedisServices.Application.Commands;

internal sealed record RedisUsageChange(
    Redis Redis,
    QuotaMutation<RedisQuotaInput> Mutation
);

/// <summary>
///     The transaction every Redis command runs in. Quota is reserved before it. Inside, the actor enters, the command
///     writes, the reserved usage is applied and the actor completes; a refusal at any point aborts all of it.
/// </summary>
internal sealed class RedisCommandTransaction(
    IQuotaUsageReservation quotas,
    CommandTransactions transactions,
    IActorTransaction actor
)
{
    public async Task<RedisCommandOutcome> RunAsync(
        RedisUsageChange change,
        Func<IClientSessionHandle, CancellationToken, Task<RedisStepOutcome>> write,
        CancellationToken cancellationToken)
    {
        var reserved = await quotas.ReserveAsync(
            new ReserveQuotaUsageRequest<RedisQuotaInput>(
                change.Redis.TenantId,
                RedisQuotaResourceKey.Create(change.Redis.Id),
                change.Mutation),
            cancellationToken);
        if (reserved is QuotaReservationError denied)
            return new RedisCommandError(new QuotaExecutionError(denied));

        await using var usage = (ReservedQuotaUsage)reserved.Value;
        return await transactions.InvokeOutcomeAsync<RedisCommandOutcome>(
            async (tx, token) => await AttemptAsync(change, write, usage, tx.Session, token) switch
            {
                RedisSaved saved => tx.Commit(saved),
                RedisCommandError error => tx.Abort(error),
            },
            cancellationToken);
    }

    /// <summary>Checks and records the actor of a repeated command that has nothing left to change.</summary>
    public Task<RedisCommandOutcome> RunUnchangedAsync(PlacedRedis placed, CancellationToken cancellationToken) =>
        transactions.InvokeOutcomeAsync<RedisCommandOutcome>(
            async (tx, token) =>
            {
                if (await actor.EnterAsync(tx.Session, token) is ActorDeclined notEntered)
                    return tx.Abort(new RedisCommandError(notEntered));
                return await actor.CompleteAsync(
                    new ActorMutation(placed.Redis.TenantId, []),
                    tx.Session,
                    token) is ActorDeclined notCompleted
                    ? tx.Abort(new RedisCommandError(notCompleted))
                    : tx.Commit(new RedisSaved(placed.Redis.Id, placed.Placement));
            },
            cancellationToken);

    private async Task<RedisCommandOutcome> AttemptAsync(
        RedisUsageChange change,
        Func<IClientSessionHandle, CancellationToken, Task<RedisStepOutcome>> write,
        ReservedQuotaUsage usage,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (await actor.EnterAsync(session, cancellationToken) is ActorDeclined notEntered)
            return new RedisCommandError(notEntered);

        var written = await write(session, cancellationToken);
        if (written is RedisCommandError error)
            return error;
        var placed = (PlacedRedis)written.Value;

        if (await usage.ApplyAsync(session, cancellationToken) is QuotaReservationCommitError notApplied)
            return new RedisCommandError(new QuotaExecutionError(notApplied));

        return await actor.CompleteAsync(
            placed.AuditEntry is { } entry
                ? new ActorMutation(change.Redis.TenantId, [entry])
                : new ActorMutation(change.Redis.TenantId, [], ChangedWithoutEntry: true),
            session,
            cancellationToken) is ActorDeclined notCompleted
            ? new RedisCommandError(notCompleted)
            : new RedisSaved(placed.Redis.Id, placed.Placement);
    }
}
