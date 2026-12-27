// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Functions.Application.Runtime.Timers;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Migrations;
using Pole.Features.Functions.Runtime.Timers;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.FunctionApps;

[Collection(IntegrationTestCollection.Global4)]
public sealed class FunctionTimerSchedulerTests(
    MongoReplicaSetFixture fixture
) : IsolatedMediatorIntegrationTestBase(fixture)
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-07-18T12:10:30Z");

    [Fact]
    public async Task FireOnce_materializes_one_durable_catch_up_occurrence_and_advances_schedule()
    {
        var timer = CreateTimer(Now.AddMinutes(-10).AddSeconds(-30));
        await DbContext.FunctionTimerStates.InsertOneAsync(timer);
        var scheduler = CreateScheduler();

        await scheduler.RunOnceAsync(CancellationToken.None);
        await scheduler.RunOnceAsync(CancellationToken.None);

        var invocation = await DbContext.FunctionInvocations
            .Find(FilterDefinition<FunctionInvocation>.Empty)
            .SingleAsync();
        Assert.Equal(FunctionInvocationState.Pending, invocation.State);
        Assert.True(invocation.IsPastDue);
        Assert.Equal(10, invocation.MissedOccurrenceCount);
        Assert.Equal(timer.RevisionId, invocation.RevisionId);
        var advanced = await DbContext.FunctionTimerStates.Find(candidate => candidate.Id == timer.Id).SingleAsync();
        Assert.True(advanced.NextOccurrenceUtc > Now);
        Assert.Null(advanced.Lease);
    }

    [Fact]
    public async Task Forbid_records_occurrence_as_skipped_when_previous_invocation_is_nonterminal()
    {
        var timer = CreateTimer(Now.AddSeconds(-30));
        var previous = FunctionInvocation.CreateTimer(
            timer.TenantId,
            timer.FunctionAppId,
            timer.RevisionId,
            timer.TriggerId,
            timer.HandlerName,
            timer.ScheduleVersion,
            Now.AddMinutes(-1),
            timer.Retry,
            Now.AddMinutes(-1));
        await DbContext.FunctionTimerStates.InsertOneAsync(timer);
        await DbContext.FunctionInvocations.InsertOneAsync(previous);

        await CreateScheduler().RunOnceAsync(CancellationToken.None);

        var invocations = await DbContext.FunctionInvocations
            .Find(candidate => candidate.TriggerId == timer.TriggerId)
            .ToListAsync();
        Assert.Equal(2, invocations.Count);
        var skipped = Assert.Single(invocations, invocation => invocation.State == FunctionInvocationState.Skipped);
        Assert.Equal(Now.AddDays(7).UtcDateTime, skipped.ExpiresAtUtc);
        Assert.Null(
            Assert.Single(invocations, invocation => invocation.State == FunctionInvocationState.Pending).ExpiresAtUtc);
        var meters = await DbContext.FunctionMeterEvents.Find(FilterDefinition<FunctionMeterEvent>.Empty).ToListAsync();
        Assert.Equal(2, meters.Count);
        var meter = Assert.Single(meters, candidate => candidate.Phase == FunctionMeterEventPhase.Completed);
        Assert.Equal(FunctionMeterOutcome.Skipped, meter.Outcome);
    }

    [Fact]
    public async Task Concurrent_schedulers_create_the_occurrence_once()
    {
        var timer = CreateTimer(Now.AddSeconds(-30));
        await DbContext.FunctionTimerStates.InsertOneAsync(timer);

        await Task.WhenAll(
            CreateScheduler().RunOnceAsync(CancellationToken.None),
            CreateScheduler().RunOnceAsync(CancellationToken.None));

        Assert.Equal(
            1,
            await DbContext.FunctionInvocations.CountDocumentsAsync(FilterDefinition<FunctionInvocation>.Empty));
        var advanced = await DbContext.FunctionTimerStates.Find(candidate => candidate.Id == timer.Id).SingleAsync();
        Assert.True(advanced.NextOccurrenceUtc > Now);
    }

    [Fact]
    public async Task Removed_invocation_is_not_created_again()
    {
        var timer = CreateTimer(Now.AddSeconds(-30));
        await DbContext.FunctionTimerStates.InsertOneAsync(timer);
        await CreateScheduler().RunOnceAsync(CancellationToken.None);
        var first = await DbContext.FunctionInvocations.Find(FilterDefinition<FunctionInvocation>.Empty).SingleAsync();
        Assert.Equal(timer.NextOccurrenceUtc, first.ScheduledForUtc);

        await DbContext.FunctionInvocations.DeleteOneAsync(candidate => candidate.Id == first.Id);
        await CreateScheduler().RunOnceAsync(CancellationToken.None);

        Assert.Equal(
            0,
            await DbContext.FunctionInvocations.CountDocumentsAsync(FilterDefinition<FunctionInvocation>.Empty));

        // The next claim of the same timer continues with the following occurrence.
        await CreateScheduler(Now.AddMinutes(1)).RunOnceAsync(CancellationToken.None);

        var next = await DbContext.FunctionInvocations.Find(FilterDefinition<FunctionInvocation>.Empty).SingleAsync();
        Assert.NotEqual(first.Id, next.Id);
        Assert.Equal(timer.NextOccurrenceUtc.AddMinutes(1), next.ScheduledForUtc);
    }

    [Fact]
    public async Task Server_that_was_off_longer_than_the_retention_catches_up_once_without_repeating_removed_runs()
    {
        var timer = CreateTimer(Now.AddSeconds(-30));
        await DbContext.FunctionTimerStates.InsertOneAsync(timer);
        await CreateScheduler().RunOnceAsync(CancellationToken.None);
        await DbContext.FunctionInvocations.DeleteManyAsync(FilterDefinition<FunctionInvocation>.Empty);

        var backAtUtc = Now.AddDays(8);
        await CreateScheduler(backAtUtc).RunOnceAsync(CancellationToken.None);
        await CreateScheduler(backAtUtc).RunOnceAsync(CancellationToken.None);

        var late = await DbContext.FunctionInvocations.Find(FilterDefinition<FunctionInvocation>.Empty).SingleAsync();
        Assert.Equal(timer.NextOccurrenceUtc.AddMinutes(1), late.ScheduledForUtc);
        Assert.Equal(FunctionInvocationState.Pending, late.State);
        Assert.True(late.IsPastDue);
        Assert.Null(late.ExpiresAtUtc);
        var advanced = await DbContext.FunctionTimerStates.Find(candidate => candidate.Id == timer.Id).SingleAsync();
        Assert.True(advanced.NextOccurrenceUtc > backAtUtc);
    }

    [Fact]
    public async Task Finished_invocations_expire_at_their_stored_date()
    {
        var index = (await Fixture.Database
            .GetCollection<BsonDocument>(FunctionInvocationExpiryMigration.CollectionName)
            .Indexes
            .List()
            .ToListAsync()).Single(candidate => candidate["name"] == FunctionInvocationExpiryMigration.ExpiryIndexName);

        Assert.Equal(new BsonDocument(nameof(FunctionInvocation.ExpiresAtUtc), 1), index["key"].AsBsonDocument);
        Assert.Equal(0, index["expireAfterSeconds"].ToInt32());
    }

    private FunctionTimerScheduler CreateScheduler(DateTimeOffset? nowUtc = null)
    {
        var time = new FixedTimeProvider(nowUtc ?? Now);
        return new FunctionTimerScheduler(
            new MongoClaimNextFunctionTimer(DbContext.FunctionTimerStates, time).InvokeAsync,
            new MongoMaterializeFunctionTimerOccurrence(
                new MongoRunTransaction(Fixture.Client),
                DbContext.FunctionTimerStates,
                DbContext.FunctionInvocations,
                DbContext.FunctionMeterEvents,
                time).InvokeAsync,
            new MongoReleaseFunctionTimerLease(DbContext.FunctionTimerStates, time).InvokeAsync,
            new FunctionTimerOptions { BatchSize = 10 },
            NullLogger<FunctionTimerScheduler>.Instance);
    }

    private static FunctionTimerState CreateTimer(DateTimeOffset nextOccurrenceUtc) => FunctionTimerState.Create(
        "tenant-1",
        "app-1",
        "revision-1",
        "trigger-1",
        "cleanup",
        "* * * * *",
        1,
        TimerConcurrencyPolicy.Forbid,
        TimerMisfirePolicy.FireOnce,
        new FunctionRetryPolicy(3, [5, 30]),
        nextOccurrenceUtc,
        nextOccurrenceUtc.AddMinutes(-1));

    private sealed class FixedTimeProvider(
        DateTimeOffset now
    ) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
