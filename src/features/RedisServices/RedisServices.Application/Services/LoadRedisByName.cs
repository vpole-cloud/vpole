// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.RedisServices.Application.Mongo;
using Pole.Features.RedisServices.Domain;

namespace Pole.Features.RedisServices.Application.Services;

/// <summary>Finds a service by its tenant-unique name. The caller has already authorized the name.</summary>
public delegate Task<Redis?> LoadRedisByName(
    string tenantId,
    string name,
    CancellationToken cancellationToken);

internal sealed class MongoLoadRedisByName(
    IMongoCollection<Redis> redisServices
)
{
    public async Task<Redis?> InvokeAsync(
        string tenantId,
        string name,
        CancellationToken cancellationToken) => await redisServices.Find(RedisFilters.ByName(tenantId, name))
        .FirstOrDefaultAsync(cancellationToken);
}
