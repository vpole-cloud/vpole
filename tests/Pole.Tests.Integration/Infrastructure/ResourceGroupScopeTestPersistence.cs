// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Functions.Domain;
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

    public static IMongoCollection<FunctionApp> FunctionApps(this IMongoDatabase database) =>
        database.GetCollection<FunctionApp>("FunctionApps");

    /// <summary>A prepared app: no revision, route binding or deployment, so it is visible but not enabled.</summary>
    public static async Task<FunctionApp> InsertPreparedFunctionAppAsync(
        this IMongoDatabase database,
        string tenantId,
        string resourceGroupId,
        string name)
    {
        var app = FunctionAppFactory.CreatePrepared(
            tenantId,
            resourceGroupId,
            new FunctionPlacementIdentity(
                ObjectId.GenerateNewId().ToString(),
                ObjectId.GenerateNewId().ToString(),
                TestData.DefaultDeploymentTargetId),
            name,
            name,
            DateTimeOffset.UtcNow,
            FunctionAppFactory.DefaultCreateOptions);
        await database.FunctionApps().InsertOneAsync(app);
        return app;
    }
}
