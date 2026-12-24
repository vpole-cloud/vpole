// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.RedisServices.Application.Commands;
using Pole.Features.RedisServices.Application.Services;
using Pole.Features.RedisServices.Domain;
using Pole.Features.RedisServices.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Features.RedisServices.Tests.Integration.RedisServices;

/// <summary>Somebody else changes the service after the handler read it and before its transaction.</summary>
public sealed class RedisConcurrentUpdateTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private bool _concurrent;

    protected override void ConfigureServices(IServiceCollection services)
    {
        var load = services.Last(item => item.ServiceType == typeof(LoadRedisByName)).ImplementationFactory!;
        services.AddScoped<LoadRedisByName>(provider => async (tenantId, name, ct) =>
        {
            var read = await ((LoadRedisByName)load(provider))(tenantId, name, ct);
            if (_concurrent)
                await DbContext.RedisServices.ReplaceOneAsync(
                    item => item.Id == read!.Id,
                    read!.ActivatePrepared(["concurrent"]),
                    cancellationToken: ct);
            return read;
        });
    }

    [Fact]
    public async Task The_other_change_stays_and_the_condition_decides_the_answer()
    {
        var group = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());
        var created = (await Mediator.Send(RedisTestData.CreateRedis(group.Name))).AssertSuccess();
        _concurrent = true;

        (await Mediator.Send(
                RedisTestData.ConfigureRedis(tags: "mine") with
                {
                    ExpectedVersions = [new ResourceVersion(created.RedisId, 2)],
                }))
            .AssertRefused<RedisRevisionChanged>();
        (await Mediator.Send(RedisTestData.ConfigureRedis(tags: "mine"))).AssertRefused<RedisUpdateConflict>();

        var redis = await DbContext.RedisServices.Find(FilterDefinition<Redis>.Empty).SingleAsync();
        Assert.Equal(["concurrent"], redis.Tags);
        Assert.Equal(4, redis.Revision);
    }
}
