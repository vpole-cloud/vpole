// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Audit.Domain;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Endpoints;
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
        var created = (await Mediator.Send(RedisTestData.CreateRedisServiceRequest(group.Id))).AssertSuccess();

        var resize = await Mediator.Send(Update(created.RedisId, new StorageDto(10, RedisTestData.DefaultStorageProfileId)));
        Assert.IsType<RedisStorageResizeUnsupported>(resize.AssertSuccess<UpdateRedisServiceOutcome>().Value);
        _ = (await Mediator.Send(
                Update(created.RedisId, new StorageDto(5, RedisTestData.DefaultStorageProfileId), large.Id)))
            .AssertSuccess();
        // Accepted and re-applied, but it changes no field: no record.
        _ = (await Mediator.Send(
                Update(created.RedisId, new StorageDto(5, RedisTestData.DefaultStorageProfileId), large.Id)))
            .AssertSuccess();
        _ = (await Mediator.Send(new DeleteRedisServiceRequest(created.RedisId, RedisTestData.TenantId, RedisTestData.User)))
            .AssertSuccess();
        _ = (await Mediator.Send(new DeleteRedisServiceRequest(created.RedisId, RedisTestData.TenantId, RedisTestData.User)))
            .AssertSuccess();

        var records = await DbContext.Database.GetCollection<TenantAuditRecord>("TenantAuditRecords")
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
                Assert.Equal(new UserAuditActorRecord(RedisTestData.User.UserId, RedisTestData.User.Email), record.Actor);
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

    private static UpdateRedisServiceRequest Update(string redisId, StorageDto storage, string? computeProfileId = null) =>
        new(
            redisId,
            new UpdateRedisServiceRequestBody(new RedisSpecDto(storage), ImmutableHashSet.Create("audited"), computeProfileId),
            RedisTestData.TenantId,
            RedisTestData.User);
}
