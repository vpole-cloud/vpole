// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.ComputeProfiles.Application.Catalog;
using Pole.Features.ComputeProfiles.Application.Common;
using Pole.Features.ComputeProfiles.Application.Realtime;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.ComputeProfiles.Events;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Events.Abstractions;
using Pole.Features.Outbox.Application.Writes;
using Pole.Features.Realtime.Contracts;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.ComputeProfiles;

[Collection(IntegrationTestCollection.Global3)]
public sealed class ComputeProfileRealtimeOutboxTests(
    MongoReplicaSetFixture fixture
) : MongoIntegrationTestBase(fixture)
{
    private const string EventType = "pole.compute-profiles/v1/compute-profile-catalog-changed";
    public override Task InitializeAsync() => base.InitializeAsync();
    public override Task DisposeAsync() => base.DisposeAsync();

    [Fact]
    public async Task AcceptedCreateUpdateAndDeletePersistMinimalCatalogFacts()
    {
        var target = ComputeProfileTestData.CreateTarget();
        await Fixture.DbContext.DeploymentTargets.InsertOneAsync(target);
        using var host = new ComputeProfilePersistenceTestHost(Fixture);
        var profile = ComputeProfileTestData.CreateProfile(target.Id);
        Assert.IsType<ComputeProfile>(
            (await host.GetRequiredService<PersistCreatedComputeProfile>()(profile, TestAuditActors.User)).Value);
        var replacement = profile with
        {
            DisplayName = "Private changed compute name",
            Revision = 2,
            UpdatedAtUtc = profile.UpdatedAtUtc.AddSeconds(1),
        };
        Assert.IsType<ComputeProfile>(
            (await host.GetRequiredService<PersistUpdatedComputeProfile>()(
                profile,
                replacement,
                TestAuditActors.User)).Value);
        Assert.IsType<ComputeProfileDeleted>(
            (await host.GetRequiredService<DeleteComputeProfile>()(profile.Id, 2, TestAuditActors.User)).Value);
        var messages = await Fixture.DbContext
            .OutboxMessages
            .Find(message => message.EventType == EventType)
            .ToListAsync();
        Assert.Equal(3, messages.Count);
        foreach (var message in messages)
        {
            Assert.Null(message.TenantId);
            var payload = JsonSerializer.Deserialize<ComputeProfileCatalogChangedEvent>(
                message.PayloadJson,
                EventExtensions.SerializerOptions)!;
            Assert.Equal(profile.Id, payload.ComputeProfileId);
            Assert.Equal("", payload.EventCore.TenantId);
            using var json = JsonDocument.Parse(message.PayloadJson);
            Assert.Equal(
                new[] { "computeProfileId", "eventCore", "revision" },
                json.RootElement.EnumerateObject().Select(property => property.Name).Order().ToArray());
            Assert.DoesNotContain(profile.DisplayName, message.PayloadJson);
            Assert.DoesNotContain(replacement.DisplayName, message.PayloadJson);
            Assert.DoesNotContain(target.Id, message.PayloadJson);
        }
    }

    [Theory]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task OutboxFailureRollsBackProfileDefaultsAndTargetReferences(string operation)
    {
        var firstTarget = ComputeProfileTestData.CreateTarget();
        var secondTarget = ComputeProfileTestData.CreateTarget();
        await Fixture.DbContext.DeploymentTargets.InsertManyAsync([firstTarget, secondTarget]);
        using var host = new ComputeProfilePersistenceTestHost(Fixture);
        var originalDefault = ComputeProfileTestData.CreateProfile(firstTarget.Id, isDefault: true);
        Assert.IsType<ComputeProfile>(
            (await host.GetRequiredService<PersistCreatedComputeProfile>()(
                originalDefault,
                TestAuditActors.User)).Value);
        var candidate = ComputeProfileTestData.CreateProfile(secondTarget.Id);
        if (operation != "create")
            Assert.IsType<ComputeProfile>(
                (await host.GetRequiredService<PersistCreatedComputeProfile>()(candidate, TestAuditActors.User)).Value);
        var profiles = Fixture.Database.GetCollection<ComputeProfile>("ComputeProfiles");
        var beforeCount = await CountEventsAsync();
        var beforeReferences = await Fixture.DbContext.DeploymentTargetReferences.Find(_ => true).ToListAsync();
        var beforeTargets = await Fixture.DbContext.DeploymentTargets.Find(_ => true).ToListAsync();
        var realStore = new MongoStoreOutboxWrites(Fixture.Database.GetCollection<OutboxMessage>("OutboxMessages"));
        StoreOutboxWrites failingStore = async (
            session, writes,
            ct) =>
        {
            await realStore.InvokeAsync(session, writes, ct);
            throw new InvalidOperationException("controlled catalog outbox failure");
        };
        using var failingHost = new ComputeProfilePersistenceTestHost(Fixture, storeOutboxWrites: failingStore);
        switch (operation)
        {
            case "create":
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    failingHost.GetRequiredService<PersistCreatedComputeProfile>()(
                        candidate with
                        {
                            IsDefault = true,
                        },
                        TestAuditActors.User));
                Assert.False(await profiles.Find(profile => profile.Id == candidate.Id).AnyAsync());
                break;
            case "update":
                var replacement = candidate with
                {
                    IsDefault = true,
                    TargetMappings = originalDefault.TargetMappings,
                    Revision = 2,
                    UpdatedAtUtc = candidate.UpdatedAtUtc.AddSeconds(1),
                };
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    failingHost.GetRequiredService<PersistUpdatedComputeProfile>()(
                        candidate,
                        replacement,
                        TestAuditActors.User));
                break;
            case "delete":
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    failingHost.GetRequiredService<DeleteComputeProfile>()(
                        candidate.Id,
                        candidate.Revision,
                        TestAuditActors.User));
                break;
        }

        if (operation != "create")
        {
            var persisted = await profiles.Find(profile => profile.Id == candidate.Id).SingleAsync();
            Assert.Equal(1, persisted.Revision);
            Assert.False(persisted.IsDefault);
            Assert.Equal(secondTarget.Id, Assert.Single(persisted.TargetMappings).DeploymentTargetId);
        }

        var activeDefault = await profiles.Find(profile => profile.Id == originalDefault.Id).SingleAsync();
        Assert.True(activeDefault.IsDefault);
        Assert.Equal(1, activeDefault.Revision);
        var afterReferences = await Fixture.DbContext.DeploymentTargetReferences.Find(_ => true).ToListAsync();
        Assert.Equal(
            beforeReferences.Select(reference => reference.Id).Order(),
            afterReferences.Select(reference => reference.Id).Order());
        foreach (var before in beforeTargets)
            Assert.Equal(
                before.ReferenceFence,
                (await Fixture.DbContext.DeploymentTargets.Find(target => target.Id == before.Id).SingleAsync())
                .ReferenceFence);
        Assert.Equal(beforeCount, await CountEventsAsync());
    }

    [Fact]
    public async Task RejectedAdmissionAndStaleUpdateAppendNoCatalogEvent()
    {
        var target = ComputeProfileTestData.CreateTarget();
        await Fixture.DbContext.DeploymentTargets.InsertOneAsync(target);
        using var host = new ComputeProfilePersistenceTestHost(Fixture);
        Assert.IsType<DeploymentTargetReferenceChangeRejected>(
            (await host.GetRequiredService<PersistCreatedComputeProfile>()(
                ComputeProfileTestData.CreateProfile(ObjectId.GenerateNewId().ToString()),
                TestAuditActors.User)).Value);
        Assert.Equal(0, await CountEventsAsync());
        var profile = ComputeProfileTestData.CreateProfile(target.Id);
        await host.GetRequiredService<PersistCreatedComputeProfile>()(profile, TestAuditActors.User);
        var updated = profile with
        {
            DisplayName = "Accepted",
            Revision = 2,
            UpdatedAtUtc = profile.UpdatedAtUtc.AddSeconds(1),
        };
        await host.GetRequiredService<PersistUpdatedComputeProfile>()(profile, updated, TestAuditActors.User);
        Assert.IsType<ComputeProfileRevisionConflict>(
            (await host.GetRequiredService<PersistUpdatedComputeProfile>()(
                profile,
                updated with
                {
                    DisplayName = "Stale",
                },
                TestAuditActors.User)).Value);
        Assert.Equal(2, await CountEventsAsync());
    }

    [Fact]
    public async Task ConsumerSeparatesAdminCatalogIdentityFromPublicEligibility()
    {
        var changes = new List<RealtimeChange>();
        var publicTopics = new List<string>();
        var consumer = new NotifyComputeProfileCatalogChangedConsumer(
            (change, _) =>
            {
                changes.Add(change);
                return Task.CompletedTask;
            },
            (topic, _) =>
            {
                publicTopics.Add(topic);
                return Task.CompletedTask;
            });
        await consumer.HandleAsync(new ComputeProfileCatalogChangedEvent("private-profile", 4));
        var hint = Assert.Single(changes);
        Assert.Equal("compute-profiles", hint.Topic);
        Assert.Null(hint.TenantId);
        Assert.Equal("private-profile", hint.ResourceId);
        Assert.Equal(4, hint.Revision);
        Assert.Equal("compute-eligibility", Assert.Single(publicTopics));
    }

    private Task<long> CountEventsAsync() => Fixture.DbContext.CountAllOutboxMessagesAsync(EventType);
}
