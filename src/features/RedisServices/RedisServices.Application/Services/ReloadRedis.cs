// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.RedisServices.Application.Mongo;
using Pole.Features.RedisServices.Domain;

namespace Pole.Features.RedisServices.Application.Services;

/// <summary>
///     Reads a service again inside the transaction that changes it. Null when it is gone or has another revision. A
///     Git actor moves the planning fence when it enters the transaction, so the replacement needs this value.
/// </summary>
public delegate Task<Redis?> ReloadRedis(
    Redis read,
    IClientSessionHandle session,
    CancellationToken cancellationToken);

internal sealed class MongoReloadRedis(
    IMongoCollection<Redis> redisServices
)
{
    public async Task<Redis?> InvokeAsync(
        Redis read,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        RedisPersistenceGuards.EnsureTransaction(session, "A repeated Redis read");
        return await redisServices.Find(session, RedisFilters.AtRevision(read)).FirstOrDefaultAsync(cancellationToken);
    }
}
