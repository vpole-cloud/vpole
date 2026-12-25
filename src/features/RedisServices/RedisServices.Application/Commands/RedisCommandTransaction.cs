// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Quotas.Contracts;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Domain;

namespace Pole.Features.RedisServices.Application.Commands;

internal sealed record RedisUsageChange(
    Redis Redis,
    QuotaMutation<RedisQuotaInput> Mutation
);

/// <summary>
///     The transaction every Redis command runs in. Quota is reserved before it, and the reserved usage is applied after
///     the command's writes. Who the actor is and what it checks belongs to <see cref="IActorCommandTransaction" />.
/// </summary>
internal sealed class RedisCommandTransaction(
    IQuotaUsageReservation quotas,
    IActorCommandTransaction transaction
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
        return await transaction.RunAsync<RedisCommandOutcome>(
            async (session, token) =>
            {
                var written = await write(session, token);
                if (written is RedisCommandError error)
                    return Refused(error);
                if (await usage.ApplyAsync(session, token) is QuotaReservationCommitError notApplied)
                    return Refused(new RedisCommandError(new QuotaExecutionError(notApplied)));

                var placed = (PlacedRedis)written.Value;
                return Saved(
                    placed,
                    placed.AuditEntry is { } entry
                        ? new ActorMutation(change.Redis.TenantId, [entry])
                        : new ActorMutation(change.Redis.TenantId, [], ChangedWithoutEntry: placed.Changed));
            },
            declined => new RedisCommandError(declined),
            cancellationToken);
    }

    /// <summary>Checks and records the actor of a repeated command that has nothing left to change.</summary>
    public Task<RedisCommandOutcome> RunUnchangedAsync(PlacedRedis placed, CancellationToken cancellationToken) =>
        transaction.RunAsync<RedisCommandOutcome>(
            (_, _) => Task.FromResult(Saved(placed, new ActorMutation(placed.Redis.TenantId, []))),
            declined => new RedisCommandError(declined),
            cancellationToken);

    private static ActorCommandStep<RedisCommandOutcome> Saved(PlacedRedis placed, ActorMutation mutation) =>
        new ActorCommandWritten<RedisCommandOutcome>(new RedisSaved(placed.Redis.Id, placed.Placement), mutation);

    private static ActorCommandStep<RedisCommandOutcome> Refused(RedisCommandError error) =>
        new ActorCommandRefused<RedisCommandOutcome>(error);
}
