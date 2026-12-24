// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Audit.Contracts;
using Pole.Features.Audit.Domain;
using Pole.Features.Outbox.Domain;
using Pole.Features.Quotas.Domain;
using Pole.Features.RedisServices.Application.Endpoints;
using Pole.Features.RedisServices.Domain;
using Pole.Features.RedisServices.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Features.RedisServices.Tests.Integration.RedisServices;

/// <summary>A deletion commits only when its actor both enters and completes the transaction.</summary>
public sealed class RedisActorTransactionTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private readonly TestActor _actor = new();

    protected override void ConfigureServices(IServiceCollection services) =>
        services.Replace(ServiceDescriptor.Scoped<IActorTransaction>(_ => _actor));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_declined_deletion_leaves_no_change(bool declinesEntry)
    {
        var group = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());
        var created = (await Mediator.Send(RedisTestData.CreateRedis(group.Name))).AssertSuccess();
        var outbox = Fixture.Database.GetCollection<OutboxMessage>("OutboxMessages");
        var audit = Fixture.Database.GetCollection<TenantAuditRecord>("TenantAuditRecords");
        var messages = await outbox.CountDocumentsAsync(FilterDefinition<OutboxMessage>.Empty);
        var records = await audit.CountDocumentsAsync(FilterDefinition<TenantAuditRecord>.Empty);
        var completions = _actor.Completions;
        _actor.DeclinesEntry = declinesEntry;
        _actor.DeclinesCompletion = !declinesEntry;

        var result = await Mediator.Send(new DeleteRedisServiceRequest(created.RedisId, RedisTestData.TenantId));

        Assert.IsType<TestDeclined>(result.AssertSuccess<DeleteRedisServiceOutcome>().Value);
        Assert.Equal(declinesEntry ? 0 : 1, _actor.Completions - completions);
        var redis = await Fixture.Database.GetCollection<Redis>("RedisServices")
            .Find(item => item.Id == created.RedisId)
            .SingleAsync();
        Assert.IsType<ActiveRedisLifecycle>(redis.Lifecycle);
        Assert.Equal(messages, await outbox.CountDocumentsAsync(FilterDefinition<OutboxMessage>.Empty));
        Assert.Equal(records, await audit.CountDocumentsAsync(FilterDefinition<TenantAuditRecord>.Empty));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_declined_creation_leaves_nothing_and_releases_its_quota(bool declinesEntry)
    {
        var group = await DbContext.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());
        _actor.DeclinesEntry = declinesEntry;
        _actor.DeclinesCompletion = !declinesEntry;

        var result = await Mediator.Send(RedisTestData.CreateRedis(group.Name));

        _ = result.AssertRefused<TestDeclined>();
        foreach (var collection in new[]
                 {
                     "RedisServices", "ResourceDeployments", "ResourceRegistrations", "OutboxMessages",
                     "TenantAuditRecords",
                 })
            Assert.Equal(
                0,
                await Fixture.Database.GetCollection<BsonDocument>(collection)
                    .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
        Assert.All(
            await Fixture.Database.GetCollection<QuotaReservation>("QuotaReservations")
                .Find(FilterDefinition<QuotaReservation>.Empty)
                .ToListAsync(),
            reservation => Assert.IsNotType<ActiveQuotaReservationState>(reservation.State));
    }

    private sealed record TestDeclined : ActorDeclined;

    private sealed class TestActor : IActorTransaction
    {
        public bool DeclinesEntry { get; set; }

        public bool DeclinesCompletion { get; set; }

        public int Completions { get; private set; }

        public Task<EnterActorOutcome> EnterAsync(IClientSessionHandle session, CancellationToken cancellationToken) =>
            Task.FromResult<EnterActorOutcome>(DeclinesEntry ? new TestDeclined() : new ActorEntered());

        public Task<CompleteActorOutcome> CompleteAsync(
            ActorMutation mutation,
            IClientSessionHandle session,
            CancellationToken cancellationToken)
        {
            Completions++;
            return Task.FromResult<CompleteActorOutcome>(
                DeclinesCompletion ? new TestDeclined() : new ActorCompleted());
        }
    }
}
