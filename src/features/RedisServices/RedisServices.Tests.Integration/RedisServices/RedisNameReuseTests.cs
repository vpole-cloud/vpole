// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.RedisServices.Application.Commands;
using Pole.Features.RedisServices.Application.Services;
using Pole.Features.RedisServices.Domain;
using Pole.Features.RedisServices.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Features.RedisServices.Tests.Integration.RedisServices;

/// <summary>Another service takes the name after the command was authorized and before its handler reads it.</summary>
public sealed class RedisNameReuseTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private bool _reuse;

    protected override void ConfigureServices(IServiceCollection services)
    {
        var load = services.Last(item => item.ServiceType == typeof(LoadRedisByName)).ImplementationFactory!;
        services.AddScoped<LoadRedisByName>(provider => async (
            tenantId, name,
            ct) =>
        {
            if (_reuse)
            {
                var original = await DbContext.RedisServices.Find(item => item.Name == name).SingleAsync(ct);
                await DbContext.RedisServices.DeleteOneAsync(item => item.Id == original.Id, ct);
                await DbContext.RedisServices.InsertOneAsync(
                    original with { Id = ObjectId.GenerateNewId().ToString() },
                    cancellationToken: ct);
            }

            return await ((LoadRedisByName)load(provider))(tenantId, name, ct);
        });
    }

    [Fact]
    public async Task Configuration_does_not_reach_the_service_that_took_the_name()
    {
        var group = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());
        var command = RedisTestData.CreateRedis(group.Name);
        (await Mediator.Send(command)).AssertSuccess();
        _reuse = true;

        var result = await Mediator.Send(new ConfigureRedis(command.TenantId, command.Name, ["changed"]));

        Assert.Equal(new RedisNameNotFound(command.Name), result.AssertRefused<RedisNameNotFound>());
        var redis = await DbContext.RedisServices.Find(FilterDefinition<Redis>.Empty).SingleAsync();
        Assert.DoesNotContain("changed", redis.Tags);
    }
}
