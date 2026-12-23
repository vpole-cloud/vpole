// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.RedisServices.Application.Mongo;
using Pole.Features.RedisServices.Domain;

namespace Pole.Features.RedisServices.Application.Services;

/// <summary>
///     Finds the group of a Redis service the caller can see, for the Mediator's resource-group check. A service
///     outside the read scope is reported with <see cref="NotFound" />, the feature's own 404.
/// </summary>
internal sealed class RedisGroupLocator(
    IMongoCollection<Redis> redisServices
) : IResourceNameLocator<Redis>
{
    public static ResourceNotFoundProblem NotFound { get; } = new(
        "redis-services.not-found",
        "Redis service not found",
        "redisId");

    public Task<string?> LocateAsync(
        TenantReadScope scope,
        string resourceId,
        CancellationToken cancellationToken) => redisServices
        .Find(RedisFilters.VisibleById(scope, resourceId))
        .Project(redis => (string?)redis.ResourceGroupId)
        .FirstOrDefaultAsync(cancellationToken);

    public async Task<LocatedResource?> LocateByNameAsync(
        TenantReadScope scope,
        string name,
        CancellationToken cancellationToken) => await redisServices
        .Find(RedisFilters.VisibleByName(scope, name))
        .Project(redis => new LocatedResource(redis.Id, redis.ResourceGroupId))
        .FirstOrDefaultAsync(cancellationToken);
}
