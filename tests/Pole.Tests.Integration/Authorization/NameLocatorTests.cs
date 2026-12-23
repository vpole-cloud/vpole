// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.RedisServices.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

/// <summary>The production locators find a named resource only in the caller's tenant and read scope.</summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed class NameLocatorTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private static readonly string OtherTenant = ObjectId.GenerateNewId().ToString();
    private static readonly string StorageProfile = ObjectId.GenerateNewId().ToString();

    [Fact]
    public async Task A_redis_service_is_found_by_name_within_the_read_scope()
    {
        var group = ObjectId.GenerateNewId().ToString();
        var otherGroup = ObjectId.GenerateNewId().ToString();
        var redis = await Fixture.Database.InsertRedisAsync(Data.TenantId, group, "cache", StorageProfile);
        await Fixture.Database.InsertRedisAsync(OtherTenant, group, "foreign", StorageProfile);
        var located = new LocatedResource(redis.Id, group);

        Assert.Equal(located, await FindRedisAsync(TenantReadScope.AllGroups(Data.TenantId), "cache"));
        Assert.Equal(located, await FindRedisAsync(Selected(group), "cache"));
        Assert.Null(await FindRedisAsync(Selected(otherGroup), "cache"));
        Assert.Null(await FindRedisAsync(Selected(), "cache"));
        Assert.Null(await FindRedisAsync(TenantReadScope.AllGroups(Data.TenantId), "foreign"));
        Assert.Null(await FindRedisAsync(TenantReadScope.AllGroups(Data.TenantId), "missing"));
    }

    [Fact]
    public async Task A_name_reused_in_a_hidden_group_is_not_found()
    {
        var group = ObjectId.GenerateNewId().ToString();
        var otherGroup = ObjectId.GenerateNewId().ToString();
        var first = await Fixture.Database.InsertRedisAsync(Data.TenantId, group, "moved", StorageProfile);
        Assert.Equal(first.Id, (await FindRedisAsync(Selected(group), "moved"))?.ResourceId);

        await Fixture.Database.RedisServices().DeleteOneAsync(item => item.Id == first.Id);
        var second = await Fixture.Database.InsertRedisAsync(Data.TenantId, otherGroup, "moved", StorageProfile);

        Assert.Null(await FindRedisAsync(Selected(group), "moved"));
        Assert.Equal(
            new LocatedResource(second.Id, otherGroup),
            await FindRedisAsync(Selected(group, otherGroup), "moved"));
    }

    [Fact]
    public async Task A_group_is_found_by_name_like_in_a_declaration()
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("Shop.EU"));
        var located = new LocatedResource(group.Id, group.Id);

        Assert.Equal(located, await FindGroupAsync(Selected(group.Id), "Shop.EU"));
        Assert.Equal(located, await FindGroupAsync(Selected(group.Id), "shop.eu"));
        Assert.Null(await FindGroupAsync(Selected(group.Id), "ShopxEU"));
        Assert.Null(await FindGroupAsync(Selected(group.Id), "Shop"));
        Assert.Null(await FindGroupAsync(Selected(ObjectId.GenerateNewId().ToString()), "Shop.EU"));
        Assert.Null(await FindGroupAsync(TenantReadScope.AllGroups(OtherTenant), "Shop.EU"));
    }

    private TenantReadScope Selected(params string[] groups) =>
        TenantReadScope.SelectedGroups(Data.TenantId, groups);

    private Task<LocatedResource?> FindRedisAsync(TenantReadScope scope, string name) =>
        FindAsync(ProductionFeatures.Locators.Find(typeof(Redis)), scope, name);

    private Task<LocatedResource?> FindGroupAsync(TenantReadScope scope, string name) =>
        FindAsync(ProductionFeatures.Locators.ResourceGroup, scope, name);

    private Task<LocatedResource?> FindAsync(
        ResourceGroupLocatorRegistration? registration,
        TenantReadScope scope,
        string name)
    {
        var locate = registration?.LocateByName;
        Assert.NotNull(locate);
        return locate(Services, scope, name, default);
    }
}
