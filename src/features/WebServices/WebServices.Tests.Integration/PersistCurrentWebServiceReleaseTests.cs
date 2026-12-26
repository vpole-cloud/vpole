// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Events.Abstractions;
using Pole.Features.Outbox.Domain;
using Pole.Features.WebServices.Application.Releases;
using Pole.Features.WebServices.Domain;
using Pole.Features.WebServices.Events;
using Pole.Observability;
using Xunit;

namespace Pole.Features.WebServices.Tests.Integration;

[Collection(nameof(WebServicesMongoCollection))]
public sealed class PersistCurrentWebServiceReleaseTests(
    WebServicesMongoFixture fixture
) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task A_newer_release_reports_the_pending_one_it_replaces()
    {
        var pending = WebServiceTestData.PendingRelease();
        var foreign = WebServiceTestData.PendingRelease() with { TenantId = ObjectId.GenerateNewId().ToString() };
        await fixture.Releases.InsertManyAsync([pending, foreign]);
        var next = WebServiceTestData.PendingRelease();

        using (TraceContext.Push(TraceContext.Create("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "correlation-newer")))
            await PersistAsync(next, commit: true);

        Assert.Equal(WebServiceReleaseOutcome.Superseded, await OutcomeAsync(pending));
        Assert.Equal(WebServiceReleaseOutcome.Pending, await OutcomeAsync(next));
        Assert.Equal(WebServiceReleaseOutcome.Pending, await OutcomeAsync(foreign));
        var message = Assert.Single(await EventsAsync());
        Assert.Equal("pole.web-services/v1/web-service-release-superseded", message.EventType);
        Assert.Equal(next.TenantId, message.TenantId);
        Assert.Equal("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", message.TraceId);
        Assert.Equal("correlation-newer", message.CorrelationId);
        var superseded = JsonSerializer.Deserialize<WebServiceReleaseSupersededEvent>(
            message.PayloadJson,
            EventExtensions.SerializerOptions)!;
        Assert.Equal(
            (pending.Id, pending.WebServiceId, next.Id, next.TenantId),
            (superseded.ReleaseId, superseded.WebServiceId, superseded.SupersededByReleaseId,
                superseded.EventCore.TenantId));
    }

    [Theory]
    [InlineData(WebServiceReleaseOutcome.Succeeded)]
    [InlineData(WebServiceReleaseOutcome.Failed)]
    [InlineData(WebServiceReleaseOutcome.Superseded)]
    public async Task An_ended_release_is_not_reported_again(WebServiceReleaseOutcome outcome)
    {
        var ended = WebServiceTestData.PendingRelease() with { Outcome = outcome };
        await fixture.Releases.InsertOneAsync(ended);

        await PersistAsync(WebServiceTestData.PendingRelease(), commit: true);

        Assert.Equal(outcome, await OutcomeAsync(ended));
        Assert.Empty(await EventsAsync());
    }

    [Fact]
    public async Task An_aborted_change_reports_nothing()
    {
        var pending = WebServiceTestData.PendingRelease();
        await fixture.Releases.InsertOneAsync(pending);

        await PersistAsync(WebServiceTestData.PendingRelease(), commit: false);

        Assert.Equal(pending.Id, (await fixture.Releases.Find(_ => true).SingleAsync()).Id);
        Assert.Equal(WebServiceReleaseOutcome.Pending, await OutcomeAsync(pending));
        Assert.Empty(await EventsAsync());
    }

    private Task<bool> PersistAsync(WebServiceRelease release, bool commit) =>
        new MongoRunTransaction(fixture.Client).InvokeOutcomeAsync<bool>(async (transaction, ct) =>
        {
            await new MongoPersistCurrentWebServiceRelease(fixture.Releases, fixture.StoreOutboxWrites).InvokeAsync(
                transaction.Session,
                release,
                ct);
            return commit ? transaction.Commit(true) : transaction.Abort(false);
        });

    private async Task<WebServiceReleaseOutcome> OutcomeAsync(WebServiceRelease release) =>
        (await fixture.Releases.Find(item => item.Id == release.Id).SingleAsync()).Outcome;

    private Task<List<OutboxMessage>> EventsAsync() => fixture.OutboxMessages.Find(_ => true).ToListAsync();
}
