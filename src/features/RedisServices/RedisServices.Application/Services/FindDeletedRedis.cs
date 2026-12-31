// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Mongo;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceDeployments.Contracts;

namespace Pole.Features.RedisServices.Application.Services;

internal sealed class MongoFindDeletedRedis(
    IMongoCollection<Redis> redisServices
) : IDeletedResourceFinder
{
    public ResourceTypeId ResourceType => RedisResourceDeployment.ResourceType;

    public async Task<IReadOnlyCollection<string>> FindAsync(
        IReadOnlyCollection<string> resourceIds,
        CancellationToken cancellationToken = default)
    {
        // A platform read over all tenants: it learns only which of the given IDs are deleted.
        var services = await redisServices.Find(RedisFilters.InAllTenants(resourceIds)).ToListAsync(cancellationToken);
        return [.. services.Where(redis => redis.IsDeleted).Select(redis => redis.Id)];
    }
}
