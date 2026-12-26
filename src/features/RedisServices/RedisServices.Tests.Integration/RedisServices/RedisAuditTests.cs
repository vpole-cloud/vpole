// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Audit.Domain;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.RedisServices.Application.Commands;
using Pole.Features.RedisServices.Application.Endpoints;
using Pole.Features.RedisServices.Domain;
using Pole.Features.RedisServices.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Features.RedisServices.Tests.Integration.RedisServices;

public sealed class RedisAuditTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    [Fact]
    public async Task Accepted_changes_record_the_user_once_and_rejected_unchanged_or_repeated_ones_record_nothing()
    {
        var group = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());
        var large = RedisTestData.SeedComputeProfile(ObjectId.GenerateNewId().ToString(), isDefault: false) with
        {
            DisplayName = "Large",
        };
        await DbContext.Database.GetCollection<ComputeProfile>("ComputeProfiles").InsertOneAsync(large);
        var created = (await Mediator.Send(RedisTestData.CreateRedis(group.Name))).AssertSuccess();

        var update = RedisTestData.ConfigureRedis(tags: "audited") with { ComputeProfile = large.TechnicalName };
        var resize = await Mediator.Send(
            update with { Storage = new RedisStorageSpec(10, RedisTestData.DefaultStorageProfileName) });
        resize.AssertRefused<RedisStorageResizeUnsupported>();
        _ = (await Mediator.Send(update)).AssertSuccess();
        // Accepted and re-applied, but it changes no field: no record.
        _ = (await Mediator.Send(update)).AssertSuccess();
        _ = (await Mediator.Send(RedisTestData.DeleteRedis())).AssertSuccess();
        _ = (await Mediator.Send(RedisTestData.DeleteRedis())).AssertSuccess();

        var records = await DbContext.Database
            .GetCollection<TenantAuditRecord>("TenantAuditRecords")
            .Find(record => record.TenantId == RedisTestData.TenantId)
            .SortBy(record => record.OccurredAtUtc)
            .ThenBy(record => record.Id)
            .ToListAsync();
        Assert.Equal(
            ["pole/redis.created", "pole/redis.updated", "pole/redis.deletion-requested"],
            records.Select(record => record.ActionId));
        Assert.All(
            records,
            record =>
            {
                Assert.Equal(
                    new UserAuditActorRecord(RedisTestData.User.UserId, RedisTestData.User.Email),
                    record.Actor);
                Assert.Equal(
                    new AuditSubjectRecord("pole/redis", created.RedisId, "redis-main", group.Id, null),
                    Assert.Single(record.Subjects));
            });
        Assert.Equal(
            [
                new AuditChangeRecord("storage.sizeGb", new AuditChangeValuesRecord(null, "5")),
                new AuditChangeRecord("storage.profile", new AuditChangeValuesRecord(null, "Standard")),
                new AuditChangeRecord("computeProfile", new AuditChangeValuesRecord(null, "Default")),
            ],
            records[0].Changes);
        Assert.Equal(
            [
                new AuditChangeRecord("computeProfile", new AuditChangeValuesRecord("Default", "Large")),
                new AuditChangeRecord("tags", null),
            ],
            records[1].Changes);
        Assert.Empty(records[2].Changes);
    }

    /// <summary>
    ///     A source can be detached while its service is still prepared. Starting it is recorded, also with the same
    ///     values; repeating that is an unchanged save.
    /// </summary>
    [Fact]
    public async Task Starting_a_prepared_service_with_its_own_values_is_recorded()
    {
        var group = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());
        var created = (await Mediator.Send(RedisTestData.CreateRedis(group.Name))).AssertSuccess();
        await DbContext.RedisServices.UpdateOneAsync(
            item => item.Id == created.RedisId,
            Builders<Redis>.Update.Set<RedisLifecycle>(item => item.Lifecycle, new PreparedRedisLifecycle()));

        _ = (await Mediator.Send(RedisTestData.ConfigureRedis())).AssertSuccess();
        _ = (await Mediator.Send(RedisTestData.ConfigureRedis())).AssertSuccess();

        var service = await DbContext.RedisServices.Find(item => item.Id == created.RedisId).SingleAsync();
        Assert.IsType<ActiveRedisLifecycle>(service.Lifecycle);
        var record = Assert.Single(
            await DbContext.Database
                .GetCollection<TenantAuditRecord>("TenantAuditRecords")
                .Find(record => record.ActionId == "pole/redis.updated")
                .ToListAsync());
        Assert.Empty(record.Changes);
    }
}
