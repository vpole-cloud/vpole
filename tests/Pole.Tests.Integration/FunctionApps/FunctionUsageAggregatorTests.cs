// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using Pole.Database;
using Pole.Features.Functions.Application.Runtime.Metering;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Migrations;
using Pole.Features.Functions.Runtime.Metering;
using Pole.Features.Functions.Runtime.Timers;
using Pole.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Pole.Tests.Integration.FunctionApps;

[Collection(IntegrationTestCollection.Global)]
public sealed class FunctionUsageAggregatorTests(
    MongoReplicaSetFixture fixture,
    ITestOutputHelper output
) : IsolatedMediatorIntegrationTestBase(fixture)
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-07-18T12:10:00Z");

    [Fact]
    public async Task Deterministic_meter_events_are_aggregated_exactly_once()
    {
        var invocation = FunctionInvocation.CreateTimer(
                "tenant-1",
                "app-1",
                "revision-1",
                "trigger-1",
                "cleanup",
                1,
                Now,
                new FunctionRetryPolicy(3, [5, 30]),
                Now)
            .AcquireDispatchLease("dispatcher", "lease", Now, Now.AddMinutes(5))
            .MarkRunning("lease", Now.AddSeconds(1));
        var started = FunctionMeterEvent.Started(invocation, Now.AddSeconds(1));
        var admitted = FunctionMeterEvent.Admitted(invocation, Now);
        var succeeded = invocation.Succeed("lease", Now.AddSeconds(3));
        var completed = FunctionMeterEvent.Completed(
            succeeded,
            FunctionMeterOutcome.Succeeded,
            executionDurationMilliseconds: 2_000,
            Now.AddSeconds(3));
        await DbContext.FunctionMeterEvents.InsertManyAsync([admitted, started, completed]);
        var clock = new FixedTimeProvider(Now.AddSeconds(5));

        await Task.WhenAll(SweepAsync(clock), SweepAsync(clock));

        var bucket = await DbContext.FunctionUsageBuckets
            .Find(FilterDefinition<FunctionUsageBucket>.Empty)
            .SingleAsync();
        Assert.Equal(1, bucket.InvocationCount);
        Assert.Equal(1, bucket.AttemptCount);
        Assert.Equal(1, bucket.SucceededAttemptCount);
        Assert.Equal(2_000, bucket.ExecutionDurationMilliseconds);
        Assert.Equal(
            3,
            await DbContext.FunctionMeterEvents.CountDocumentsAsync(meter => meter.AggregatedAtUtc != null));

        await SweepAsync(clock);
        var unchanged = await DbContext.FunctionUsageBuckets
            .Find(FilterDefinition<FunctionUsageBucket>.Empty)
            .SingleAsync();
        Assert.Equal(bucket, unchanged);
    }

    [Theory]
    [InlineData(1_000)]
    [InlineData(long.MaxValue)]
    public async Task Record_that_cannot_be_counted_does_not_hold_up_other_tenants(long executionDurationMilliseconds)
    {
        // The second and third record may not fit into the sum of the hour any more. Then they always fail, and there
        // are more of them than one sweep takes.
        var other = Completed("tenant-2", 4, 5);
        await DbContext.FunctionMeterEvents.InsertManyAsync(
        [
            Completed("tenant-1", 1, executionDurationMilliseconds),
            Completed("tenant-1", 2, executionDurationMilliseconds),
            Completed("tenant-1", 3, executionDurationMilliseconds),
            other,
        ]);
        var clock = new FixedTimeProvider(Now.AddMinutes(1));

        for (var sweep = 0; sweep < 4; sweep++)
            await SweepAsync(clock, batchSize: 1);

        Assert.NotNull((await LoadAsync(other)).AggregatedAtUtc);
    }

    [Fact]
    public async Task Record_that_cannot_be_read_is_logged_and_does_not_hold_up_the_others()
    {
        var other = Completed("tenant-1", 2, 5);
        await DbContext.FunctionMeterEvents.InsertOneAsync(other);
        await Documents.InsertOneAsync(
            new BsonDocument
            {
                ["_id"] = "from-another-version",
                ["TenantId"] = "tenant-2",
                ["Phase"] = "Unknown",
                [nameof(FunctionMeterEvent.AggregationDueAtUtc)] = Now.UtcDateTime,
            });
        var log = new RecordingLogger();

        await SweepAsync(new FixedTimeProvider(Now.AddMinutes(1)), log: log);

        Assert.NotNull((await LoadAsync(other)).AggregatedAtUtc);
        var line = Assert.Single(log.Lines);
        Assert.Contains("from-another-version", line);
        Assert.DoesNotContain("tenant-2", line);
    }

    [Fact]
    public async Task Failed_record_is_tried_again_after_ten_minutes_and_counts_in_its_own_hour()
    {
        var meter = Completed("tenant-1", 1, 5);
        await DbContext.FunctionMeterEvents.InsertOneAsync(meter);
        await Documents.UpdateOneAsync(ById(meter), Builders<BsonDocument>.Update.Set("Phase", "Unknown"));
        var log = new RecordingLogger();
        var clock = new FixedTimeProvider(Now.AddHours(2));

        await SweepAsync(clock, log: log);
        clock.Advance(TimeSpan.FromMinutes(9));
        await SweepAsync(clock, log: log);
        Assert.Single(log.Lines);

        await Documents.UpdateOneAsync(
            ById(meter),
            Builders<BsonDocument>.Update.Set("Phase", meter.ToBsonDocument()["Phase"]));
        await SweepAsync(clock, log: log);
        Assert.Null((await LoadAsync(meter)).AggregatedAtUtc);
        clock.Advance(TimeSpan.FromMinutes(1));
        await SweepAsync(clock, log: log);

        Assert.Single(log.Lines);
        var usage = await DbContext.FunctionUsageBuckets
            .Find(FilterDefinition<FunctionUsageBucket>.Empty)
            .SingleAsync();
        Assert.Equal(FunctionUsageBucket.ToHour(Now), usage.HourUtc);
        Assert.Equal(1, usage.SucceededAttemptCount);
    }

    [Fact]
    public async Task Servers_that_count_the_same_records_postpone_and_log_nothing()
    {
        var records = Enumerable.Range(1, 20).Select(second => Completed("tenant-1", second, 5)).ToArray();
        await DbContext.FunctionMeterEvents.InsertManyAsync(records);
        var log = new RecordingLogger();
        var clock = new FixedTimeProvider(Now.AddMinutes(1));

        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => SweepAsync(clock, log: log)));

        Assert.Empty(log.Lines);
        var usage = await DbContext.FunctionUsageBuckets
            .Find(FilterDefinition<FunctionUsageBucket>.Empty)
            .SingleAsync();
        Assert.Equal(records.Length, usage.SucceededAttemptCount);
        var counted = await DbContext.FunctionMeterEvents
            .Find(FilterDefinition<FunctionMeterEvent>.Empty)
            .ToListAsync();
        Assert.All(counted, meter => Assert.Equal(meter.OccurredAtUtcDateTime, meter.AggregationDueAtUtc));
    }

    [Fact]
    public async Task Failure_after_another_server_counted_the_record_is_not_logged()
    {
        var meter = Completed("tenant-1", 1, 5);
        await DbContext.FunctionMeterEvents.InsertOneAsync(meter);
        var log = new RecordingLogger();
        var clock = new FixedTimeProvider(Now.AddMinutes(1));
        var count = Aggregate(clock);

        await SweepAsync(
            clock,
            log: log,
            aggregate: async (id, cancellationToken) =>
            {
                await count(id, cancellationToken);
                throw new MongoException("The answer to this server is lost.");
            });

        Assert.Empty(log.Lines);
        Assert.Equal(meter.AggregationDueAtUtc, (await LoadAsync(meter)).AggregationDueAtUtc);
    }

    [Fact]
    public async Task Servers_that_fail_on_the_same_record_postpone_and_log_it_once()
    {
        var meter = Completed("tenant-1", 1, 5);
        await DbContext.FunctionMeterEvents.InsertOneAsync(meter);
        var log = new RecordingLogger();
        var first = new FixedTimeProvider(Now.AddMinutes(1));
        var second = new FixedTimeProvider(Now.AddMinutes(2));

        // The second server has the record in its sweep, and the first server postpones it before the second one fails.
        await SweepAsync(
            second,
            log: log,
            aggregate: async (_, _) =>
            {
                await SweepAsync(first, log: log, aggregate: (_, _) => throw new MongoException("First server."));
                throw new MongoException("Second server.");
            });

        Assert.Contains("First server.", Assert.Single(log.Lines));
        Assert.Equal(Now.AddMinutes(11).UtcDateTime, (await LoadAsync(meter)).AggregationDueAtUtc);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stopping_server_postpones_and_logs_nothing(bool driverReportsCancellation)
    {
        var meter = Completed("tenant-1", 1, 5);
        await DbContext.FunctionMeterEvents.InsertOneAsync(meter);
        var log = new RecordingLogger();
        using var stopping = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SweepAsync(
            new FixedTimeProvider(Now.AddMinutes(1)),
            log: log,
            aggregate: (_, cancellationToken) =>
            {
                stopping.Cancel();
                throw driverReportsCancellation
                    ? new OperationCanceledException(cancellationToken)
                    : new MongoException("The connection was closed.");
            },
            cancellationToken: stopping.Token));

        Assert.Empty(log.Lines);
        Assert.Equal(meter.AggregationDueAtUtc, (await LoadAsync(meter)).AggregationDueAtUtc);
    }

    [Fact]
    public async Task Sweep_cancelled_inside_a_transaction_leaves_the_record_due()
    {
        var meter = Completed("tenant-1", 1, 5);
        await DbContext.FunctionMeterEvents.InsertOneAsync(meter);
        var log = new RecordingLogger();
        using var stopping = new CancellationTokenSource();
        using var client = MongoCommandTrigger.CreateClient(
            fixture.ConnectionString,
            succeeded: command =>
            {
                if (command == "findAndModify")
                    stopping.Cancel();
            });
        var database = client.GetDatabase(Fixture.Database.DatabaseNamespace.DatabaseName);
        var clock = new FixedTimeProvider(Now.AddMinutes(1));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SweepAsync(
            clock,
            log: log,
            aggregate: new MongoAggregateFunctionMeterEvent(
                new MongoRunTransaction(client),
                database.GetCollection<FunctionMeterEvent>(
                    DbContext.FunctionMeterEvents.CollectionNamespace.CollectionName),
                database.GetCollection<FunctionUsageBucket>(
                    DbContext.FunctionUsageBuckets.CollectionNamespace.CollectionName),
                clock).InvokeAsync,
            cancellationToken: stopping.Token));

        await MongoCommandTrigger.AssertNoOpenTransactionAsync(Fixture.Client);
        Assert.Empty(log.Lines);
        Assert.Equal(meter, await LoadAsync(meter));
        await SweepAsync(clock);
        Assert.NotNull((await LoadAsync(meter)).AggregatedAtUtc);
    }

    [Fact]
    public async Task Repeated_record_of_a_request_keeps_the_first_time()
    {
        PersistFunctionMeterEvent persist
            = new MongoPersistFunctionMeterEvent(DbContext.FunctionMeterEvents).InvokeAsync;
        var first = Completed("tenant-1", 1, 5);
        await persist(first);

        // The same end of the same attempt, seen a second later.
        await persist(
            first with
            {
                OccurredAtUtc = first.OccurredAtUtc.AddSeconds(1),
                OccurredAtUtcDateTime = first.OccurredAtUtcDateTime.AddSeconds(1),
                ExecutionDurationMilliseconds = 1_005,
            });

        var kept = await DbContext.FunctionMeterEvents.Find(FilterDefinition<FunctionMeterEvent>.Empty).SingleAsync();
        Assert.Equal(first, kept);
    }

    /// <summary>50 records wait for a sweep behind 2,000 postponed and 2,000 counted ones.</summary>
    [Fact]
    public async Task Sweep_reads_only_the_records_that_are_due()
    {
        await new FunctionDurableExecutionMigration().Up(Fixture.Database);
        var now = Now.AddMinutes(30);
        var records = Enumerable.Range(1, 4_050)
            .Select(index => Completed("tenant-1", index % 60, 5) with { Id = $"record-{index}" })
            .Select((meter, index) => index switch
            {
                < 2_000 => meter with { AggregationDueAtUtc = now.AddMinutes(5).UtcDateTime },
                < 4_000 => meter with { AggregatedAtUtc = Now },
                _ => meter,
            });
        await DbContext.FunctionMeterEvents.InsertManyAsync(records);
        BsonDocument? find = null;
        var settings = Fixture.Client.Settings.Clone();
        settings.ClusterConfigurator = cluster => cluster.Subscribe<CommandStartedEvent>(command =>
        {
            if (command.CommandName == "find")
                find = command.Command.DeepClone().AsBsonDocument;
        });
        using var client = new MongoClient(settings);
        var meters = DbContext.FunctionMeterEvents.CollectionNamespace;

        var due = await new MongoLoadUnaggregatedFunctionMeterEvents(
            client.GetDatabase(meters.DatabaseNamespace.DatabaseName)
                .GetCollection<FunctionMeterEvent>(meters.CollectionName),
            new FixedTimeProvider(now)).InvokeAsync(take: 20);

        Assert.Equal(20, due.Count);
        var command = new BsonDocument(
            find!.Where(element => element.Name is "find" or "filter" or "sort" or "limit" or "projection"));
        var explained = await Fixture.Database.RunCommandAsync<BsonDocument>(
            new BsonDocument { ["explain"] = command, ["verbosity"] = "executionStats" });
        var plan = explained["queryPlanner"]["winningPlan"].ToJson();
        output.WriteLine($"{explained["executionStats"]["totalDocsExamined"]} documents, {plan}");
        Assert.Contains("IX_FunctionMeterEvents_Aggregation", plan);
        Assert.DoesNotContain("\"SORT\"", plan);
        Assert.Equal(20, explained["executionStats"]["totalDocsExamined"].ToInt32());
    }

    private IMongoCollection<BsonDocument> Documents =>
        DbContext.FunctionMeterEvents.Database.GetCollection<BsonDocument>(
            DbContext.FunctionMeterEvents.CollectionNamespace.CollectionName);

    private static FilterDefinition<BsonDocument> ById(FunctionMeterEvent meter) =>
        Builders<BsonDocument>.Filter.Eq("_id", meter.Id);

    private Task<FunctionMeterEvent> LoadAsync(FunctionMeterEvent meter) => DbContext.FunctionMeterEvents
        .Find(candidate => candidate.Id == meter.Id)
        .SingleAsync();

    private AggregateFunctionMeterEvent Aggregate(TimeProvider clock) => new MongoAggregateFunctionMeterEvent(
        new MongoRunTransaction(Fixture.Client),
        DbContext.FunctionMeterEvents,
        DbContext.FunctionUsageBuckets,
        clock).InvokeAsync;

    private Task SweepAsync(
        TimeProvider clock,
        int batchSize = 50,
        ILogger<FunctionUsageAggregator>? log = null,
        AggregateFunctionMeterEvent? aggregate = null,
        CancellationToken cancellationToken = default) => new FunctionUsageAggregator(
        new MongoLoadUnaggregatedFunctionMeterEvents(DbContext.FunctionMeterEvents, clock).InvokeAsync,
        aggregate ?? Aggregate(clock),
        new MongoPostponeFunctionMeterEvent(DbContext.FunctionMeterEvents, clock).InvokeAsync,
        new FunctionTimerOptions { BatchSize = batchSize },
        log ?? NullLogger<FunctionUsageAggregator>.Instance).RunOnceAsync(cancellationToken);

    private static FunctionMeterEvent Completed(
        string tenantId,
        int second,
        long executionDurationMilliseconds) => FunctionMeterEvent.CreateFact(
        new FunctionMeterDimensions(
            tenantId,
            $"app-of-{tenantId}",
            "revision-1",
            "trigger-1",
            "webhook",
            FunctionMeterTriggerKind.Http),
        $"invocation-{second}",
        attemptNumber: 1,
        FunctionMeterEventPhase.Completed,
        FunctionMeterOutcome.Succeeded,
        executionDurationMilliseconds,
        Now.AddSeconds(second));

    /// <summary>Keeps every line as a console shows it, with its error.</summary>
    private sealed class RecordingLogger : ILogger<FunctionUsageAggregator>
    {
        private readonly ConcurrentQueue<string> lines = [];

        public IReadOnlyCollection<string> Lines => lines;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) => lines.Enqueue($"{formatter(state, exception)} {exception}");
    }

    private sealed class FixedTimeProvider(
        DateTimeOffset now
    ) : TimeProvider
    {
        private DateTimeOffset utcNow = now;

        public override DateTimeOffset GetUtcNow() => utcNow;

        public void Advance(TimeSpan time) => utcNow += time;
    }
}
