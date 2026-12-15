// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.RedisServices.Domain;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>
///     Stores group-owned resources directly, for read-scope contract and role-matrix tests that need a real
///     resource in a group but none of its runtime state.
/// </summary>
public static class ResourceGroupScopeTestPersistence
{
    public static IMongoCollection<Redis> RedisServices(this IMongoDatabase database) =>
        database.GetCollection<Redis>("RedisServices");

    public static async Task<Redis> InsertRedisAsync(
        this IMongoDatabase database,
        string tenantId,
        string resourceGroupId,
        string name,
        string storageProfileId)
    {
        var redis = RedisFactory.Create(
            tenantId,
            name,
            resourceGroupId,
            new RedisSpec(new Storage(1, storageProfileId)),
            RedisFactory.DefaultCreateOptions);
        await database.RedisServices().InsertOneAsync(redis);
        return redis;
    }
}
