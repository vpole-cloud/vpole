// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.RedisServices.Application.Mongo;
using Pole.Features.RedisServices.Domain;

namespace Pole.Features.RedisServices.Application.Services;

/// <summary>A user-facing page: <paramref name="Scope" /> is the tenant and the groups the caller may list.</summary>
public sealed record RedisListQuery(
    TenantReadScope Scope,
    string? Search,
    int PageNumber,
    int PageSize
)
{
    public int Skip => checked((PageNumber - 1) * PageSize);
}

public sealed record RedisPage(
    IReadOnlyList<Redis> Items,
    long TotalCount
);

public delegate Task<RedisPage> LoadRedisPage(RedisListQuery query, CancellationToken cancellationToken = default);

internal sealed class MongoLoadRedisPage(
    IMongoCollection<Redis> redisServices
)
{
    public async Task<RedisPage> InvokeAsync(RedisListQuery query, CancellationToken cancellationToken = default)
    {
        RedisPersistenceGuards.EnsureListQuery(query);
        var filter = RedisFilters.ForList(query);
        var totalCount = await redisServices.CountDocumentsAsync(filter, cancellationToken: cancellationToken);
        var items = await redisServices.Find(filter)
            // Names are unique per tenant, so the tenant/name index orders every page.
            .Sort(Builders<Redis>.Sort.Ascending(redis => redis.Name))
            .Skip(query.Skip)
            .Limit(query.PageSize)
            .ToListAsync(cancellationToken);
        return new RedisPage(items, totalCount);
    }
}
