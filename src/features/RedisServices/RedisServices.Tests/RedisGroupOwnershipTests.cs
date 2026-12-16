// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using Pole.Features.RedisServices.Application.Services;
using Pole.Features.RedisServices.Domain;
using Pole.Multitenancy.Primitives;
using Xunit;

namespace Pole.Features.RedisServices.Tests;

public sealed class RedisGroupOwnershipTests
{
    [Fact]
    public void A_redis_service_is_owned_by_its_resource_group()
    {
        var redis = Service();

        IResourceGroupOwned owned = redis;
        Assert.Equal(redis.ResourceGroupId, owned.ResourceGroupId);
        Assert.Equal(redis.TenantId, owned.TenantId);
    }

    [Fact]
    public void A_replacement_cannot_move_the_service_to_another_group()
    {
        var redis = Service();
        var moved = redis with { ResourceGroupId = ObjectId.GenerateNewId().ToString() };

        var error = Assert.Throws<InvalidOperationException>(() =>
            RedisPersistenceGuards.EnsureSameIdentity(redis, moved));
        Assert.Contains("resource group", error.Message);
        RedisPersistenceGuards.EnsureSameIdentity(redis, redis with { Revision = redis.Revision + 1 });
    }

    private static Redis Service() => RedisFactory.Create(
        ObjectId.GenerateNewId().ToString(),
        "cache",
        ObjectId.GenerateNewId().ToString(),
        new RedisSpec(new Storage(1, ObjectId.GenerateNewId().ToString())),
        RedisFactory.DefaultCreateOptions);
}
