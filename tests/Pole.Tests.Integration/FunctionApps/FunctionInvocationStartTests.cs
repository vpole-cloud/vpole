// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Audit.Contracts;
using Pole.Features.Audit.Domain;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Invocations;
using Pole.Features.Functions.Application.Lifecycle;
using Pole.Features.Functions.Application.Runtime.Timers;
using Pole.Features.Functions.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.FunctionApps;

/// <summary>What a person's start of a timer does to the timer, and what happens when something else is faster.</summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed class FunctionInvocationStartTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private static readonly FunctionInvocationStarter Ada = new("user-ada", "ada@example.com");

    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        Services.ActAs(Data.User);
    }

    [Theory]
    [InlineData(TimerConcurrencyPolicy.Allow)]
    [InlineData(TimerConcurrencyPolicy.Forbid)]
    public async Task Start_adds_one_pending_run_of_the_active_revision_and_leaves_the_schedule(
        TimerConcurrencyPolicy policy)
    {
        var (appId, revisionId, timer) = await CreatePromotedAppAsync(policy);

        var id = Started(await StartAsync(appId, "key-1"));

        var run = Assert.Single(await RunsAsync(appId));
        Assert.Equal(id, run.Id);
        Assert.Equal(revisionId, run.RevisionId);
        Assert.Equal(FunctionInvocationState.Pending, run.State);
        Assert.Equal(Ada, run.StartedBy);
        Assert.Equal(_now, run.ScheduledForUtc);
        Assert.False(run.IsPastDue);
        Assert.Equal(timer.Retry.MaxAttempts, run.Retry.MaxAttempts);
        Assert.Equal(timer.Retry.BackoffSeconds, run.Retry.BackoffSeconds);
        Assert.True(run.HasValidState());
        var after = await TimerAsync(appId);
        Assert.Equal(timer.NextOccurrenceUtc, after.NextOccurrenceUtc);
        Assert.Equal(timer.ScheduleVersion, after.ScheduleVersion);
        var meter = await DbContext.FunctionMeterEvents.Find(candidate => candidate.InvocationId == id).SingleAsync();
        Assert.Equal(FunctionMeterEventPhase.Admitted, meter.Phase);
    }

    [Fact]
    public async Task Same_key_answers_with_its_run_after_it_finished_and_after_the_timer_went_off()
    {
        var (appId, _, _) = await CreatePromotedAppAsync(TimerConcurrencyPolicy.Forbid);
        var id = Started(await StartAsync(appId, "key-1"));
        Assert.Equal(id, Started(await StartAsync(appId, "key-1")));

        await FinishAsync(id);
        Assert.Equal(id, Started(await StartAsync(appId, "key-1")));

        await DbContext.FunctionTimerStates.UpdateOneAsync(
            timer => timer.FunctionAppId == appId,
            Builders<FunctionTimerState>.Update.Set(timer => timer.Enabled, false));
        Assert.Equal(id, Started(await StartAsync(appId, "key-1")));
        Assert.IsType<FunctionTimerNotActive>(Refusal(await StartAsync(appId, "key-2")));

        await DbContext.FunctionApps.UpdateOneAsync(
            app => app.Id == appId,
            Builders<FunctionApp>.Update.Set(app => app.ActiveRevisionId, null));
        Assert.Equal(id, Started(await StartAsync(appId, "key-1")));
        Assert.IsType<FunctionHasNoActiveRevision>(Refusal(await StartAsync(appId, "key-2")));
        Assert.Single(await RunsAsync(appId));
    }

    [Fact]
    public async Task Only_a_timer_of_this_tenant_and_this_app_can_be_started()
    {
        var (appId, _, _) = await CreatePromotedAppAsync(TimerConcurrencyPolicy.Allow);

        Assert.IsType<FunctionHandlerNotFound>(Refusal(await StartAsync(appId, "key-1", handler: "Cleanup")));
        Assert.IsType<FunctionHandlerIsNotTimer>(Refusal(await StartAsync(appId, "key-1", handler: "status")));
        Assert.IsType<FunctionAppNotFound>(
            Refusal(await StartAsync(appId, "key-1", tenantId: "507f1f77bcf86cd799439012")));
        Assert.Empty(await RunsAsync(appId));
    }

    [Theory]
    [InlineData(TimerConcurrencyPolicy.Allow)]
    [InlineData(TimerConcurrencyPolicy.Forbid)]
    public async Task A_person_has_at_most_one_unfinished_run_of_a_timer(TimerConcurrencyPolicy policy)
    {
        var (appId, _, _) = await CreatePromotedAppAsync(policy);
        var first = Started(await StartAsync(appId, "key-1"));

        var refused = Assert.IsType<FunctionInvocationAlreadyStarted>(Refusal(await StartAsync(appId, "key-2")));
        Assert.Equal(first, refused.InvocationId);

        await FinishAsync(first);
        Assert.NotEqual(first, Started(await StartAsync(appId, "key-2", _now.AddMinutes(1))));
        Assert.Equal(2, (await RunsAsync(appId)).Count);
    }

    [Theory]
    [InlineData(TimerConcurrencyPolicy.Allow)]
    [InlineData(TimerConcurrencyPolicy.Forbid)]
    public async Task Planned_run_that_is_not_finished_stops_a_start_only_when_the_timer_forbids_overlaps(
        TimerConcurrencyPolicy policy)
    {
        var (appId, _, timer) = await CreatePromotedAppAsync(policy);
        await PlannedRunAsync(timer);

        var outcome = await StartAsync(appId, "key-1");

        if (policy == TimerConcurrencyPolicy.Forbid)
            Assert.IsType<FunctionTimerOverlapForbidden>(Refusal(outcome));
        else
            Started(outcome);
        Assert.Equal(policy == TimerConcurrencyPolicy.Forbid ? 1 : 2, (await RunsAsync(appId)).Count);
    }

    [Theory]
    [InlineData(TimerConcurrencyPolicy.Allow, FunctionInvocationState.Pending)]
    [InlineData(TimerConcurrencyPolicy.Forbid, FunctionInvocationState.Skipped)]
    public async Task Planned_run_sees_the_run_of_a_person(
        TimerConcurrencyPolicy policy,
        FunctionInvocationState expected)
    {
        var (appId, _, timer) = await CreatePromotedAppAsync(policy);
        Started(await StartAsync(appId, "key-1"));

        await PlannedRunAsync(timer);

        var planned = Assert.Single(await RunsAsync(appId), run => run.StartedBy is null);
        Assert.Equal(expected, planned.State);
        Assert.True((await TimerAsync(appId)).NextOccurrenceUtc > timer.NextOccurrenceUtc);
    }

    [Fact]
    public async Task Start_exactly_at_a_planned_time_does_not_take_the_place_of_the_planned_run()
    {
        var (appId, _, timer) = await CreatePromotedAppAsync(TimerConcurrencyPolicy.Allow);
        Started(await StartAsync(appId, "key-1", timer.NextOccurrenceUtc));

        await PlannedRunAsync(timer);

        var planned = Assert.Single(await RunsAsync(appId), run => run.StartedBy is null);
        Assert.Equal(timer.NextOccurrenceUtc, planned.ScheduledForUtc);
    }

    /// <summary>
    ///     The faster one commits after this start has its snapshot and before it writes. The two have different times,
    ///     as two people have: with the same time the unique index of the scheduled times would already stop one.
    /// </summary>
    [Fact]
    public async Task Faster_start_with_another_key_wins_also_when_the_timer_allows_overlaps()
    {
        var (appId, _, _) = await CreatePromotedAppAsync(TimerConcurrencyPolicy.Allow);
        string? faster = null;

        var outcome = await StartAfterAsync(
            appId,
            "key-1",
            async () => faster = Started(await StartAsync(appId, "key-2", _now.AddMilliseconds(5))));

        Assert.Equal(faster, Assert.IsType<FunctionInvocationAlreadyStarted>(Refusal(outcome)).InvocationId);
        Assert.Equal(faster, Assert.Single(await RunsAsync(appId)).Id);
        Assert.Equal(1, await AdmittedAsync(appId));
    }

    [Fact]
    public async Task Faster_start_with_the_same_key_gives_both_the_same_run()
    {
        var (appId, _, _) = await CreatePromotedAppAsync(TimerConcurrencyPolicy.Allow);
        string? faster = null;

        var outcome = await StartAfterAsync(
            appId,
            "key-1",
            async () => faster = Started(await StartAsync(appId, "key-1", _now.AddMilliseconds(5))));

        Assert.Equal(faster, Started(outcome));
        Assert.Single(await RunsAsync(appId));
        Assert.Equal(1, await AdmittedAsync(appId));
    }

    [Fact]
    public async Task Faster_planned_run_stops_a_start_when_the_timer_forbids_overlaps()
    {
        var (appId, _, timer) = await CreatePromotedAppAsync(TimerConcurrencyPolicy.Forbid);

        var outcome = await StartAfterAsync(appId, "key-1", () => PlannedRunAsync(timer));

        Assert.IsType<FunctionTimerOverlapForbidden>(Refusal(outcome));
        Assert.Null(Assert.Single(await RunsAsync(appId)).StartedBy);
    }

    [Fact]
    public async Task Faster_retry_stops_a_start_when_the_timer_forbids_overlaps()
    {
        var (appId, _, _) = await CreatePromotedAppAsync(TimerConcurrencyPolicy.Forbid);
        var failed = Started(await StartAsync(appId, "key-1"));
        await FailAsync(failed);

        var outcome = await StartAfterAsync(
            appId,
            "key-2",
            async () => Assert.Null(RetryRefusal(await RetryAsync(appId, failed))));

        Assert.Equal(failed, Assert.IsType<FunctionInvocationAlreadyStarted>(Refusal(outcome)).InvocationId);
        Assert.Equal(FunctionInvocationState.RetryScheduled, Assert.Single(await RunsAsync(appId)).State);
    }

    [Fact]
    public async Task Faster_start_stops_a_retry_when_the_timer_forbids_overlaps()
    {
        var (appId, _, _) = await CreatePromotedAppAsync(TimerConcurrencyPolicy.Forbid);
        var failed = Started(await StartAsync(appId, "key-1"));
        await FailAsync(failed);
        string? started = null;

        var outcome = await RetryAfterAsync(
            appId,
            failed,
            async () => started = Started(await StartAsync(appId, "key-2", _now.AddMinutes(1))));

        Assert.IsType<FunctionInvocationConcurrencyForbidden>(RetryRefusal(outcome));
        Assert.Equal(started, Assert.Single(await RunsAsync(appId), run => run.State.IsNonTerminal()).Id);
    }

    [Fact]
    public async Task Audit_names_the_person_the_function_and_the_run_once()
    {
        var (appId, _, _) = await CreatePromotedAppAsync(TimerConcurrencyPolicy.Allow);
        var id = Started(await StartAsync(appId, "key-1"));

        Started(await StartAsync(appId, "key-1"));
        Refusal(await StartAsync(appId, "key-2"));

        var record = Assert.Single(
            await Fixture.Database.AuditRecordsForAsync(Data.TenantId, appId),
            item => item.ActionId == "pole/function-app.run-started");
        Assert.Equal(
            [("pole/function-app", appId), ("pole/function-invocation", id)],
            record.Subjects.Select(subject => (subject.Type, subject.Id)));
        var actor = Assert.IsType<UserAuditActorRecord>(record.Actor);
        Assert.Equal((Ada.UserId, Ada.Email), (actor.UserId, actor.Email));
        Assert.Empty(record.Changes);
    }

    [Fact]
    public async Task Revision_that_becomes_active_meanwhile_gets_the_run()
    {
        var (appId, first, _) = await CreatePromotedAppAsync(TimerConcurrencyPolicy.Allow);
        var second = (await Mediator.Send(
                new ConfigureFunctionApp(
                    Data.TenantId,
                    "timer-functions",
                    Spec(TimerConcurrencyPolicy.Allow, "v2"),
                    [])))
            .RequireSuccess()
            .RevisionId!;

        Started(await StartAfterAsync(appId, "key-1", () => PromoteAsync(appId, second)));

        Assert.NotEqual(first, second);
        Assert.Equal(second, Assert.Single(await RunsAsync(appId)).RevisionId);
    }

    [Fact]
    public async Task Faster_deletion_stops_a_start()
    {
        var (appId, _, _) = await CreatePromotedAppAsync(TimerConcurrencyPolicy.Allow);

        var outcome = await StartAfterAsync(
            appId,
            "key-1",
            async () => (await Mediator.Send(new DeleteFunctionApp(Data.TenantId, "timer-functions")))
                .RequireSuccess());

        Assert.IsType<FunctionTimerNotActive>(Refusal(outcome));
        Assert.Empty(await RunsAsync(appId));
    }

    [Fact]
    public async Task Many_starts_and_a_planned_run_at_once_leave_one_unfinished_run_when_overlaps_are_forbidden()
    {
        var (appId, _, timer) = await CreatePromotedAppAsync(TimerConcurrencyPolicy.Forbid);
        var starts = Enumerable.Range(0, 6)
            .Select(index => Task.Run(() => StartAsync(appId, $"key-{index % 3}", _now.AddMilliseconds(index))));

        await Task.WhenAll([.. starts, Task.Run(() => PlannedRunAsync(timer))]);

        var runs = await RunsAsync(appId);
        Assert.Single(runs, run => run.State.IsNonTerminal());
        Assert.InRange(runs.Count(run => run.StartedBy is not null), 0, 1);
        Assert.Single(runs, run => run.StartedBy is null);
    }

    private Task<StartFunctionInvocationOutcome> StartAsync(
        string appId,
        string key,
        DateTimeOffset? nowUtc = null,
        string handler = "cleanup",
        string? tenantId = null) => Services.GetRequiredService<StartFunctionInvocation>()(
        tenantId ?? Data.TenantId,
        appId,
        handler,
        key,
        Ada,
        nowUtc ?? _now);

    private async Task<StartFunctionInvocationOutcome> StartAfterAsync(
        string appId,
        string key,
        Func<Task> faster)
    {
        var race = new Race<StartFunctionInvocationOutcome>(this, appId, faster);
        var outcome = await new MongoStartFunctionInvocation(
            DbContext.FunctionApps,
            DbContext.FunctionRevisions,
            DbContext.FunctionInvocations,
            DbContext.FunctionTimerStates,
            DbContext.FunctionMeterEvents,
            race.RunAsync,
            Services.GetRequiredService<AppendTenantAuditRecord>()).InvokeAsync(
            Data.TenantId,
            appId,
            "cleanup",
            key,
            Ada,
            _now);
        Assert.Equal(2, race.Attempts);
        return outcome;
    }

    private Task<PersistRetriedFunctionInvocationOutcome> RetryAsync(string appId, string invocationId) =>
        Services.GetRequiredService<RetryFunctionInvocation>()(
            Data.TenantId,
            appId,
            invocationId,
            new AuditUserActor(Ada.UserId, Ada.Email),
            _now.AddSeconds(2));

    private async Task<PersistRetriedFunctionInvocationOutcome> RetryAfterAsync(
        string appId,
        string invocationId,
        Func<Task> faster)
    {
        var race = new Race<PersistRetriedFunctionInvocationOutcome>(this, appId, faster);
        var outcome = await new MongoRetryFunctionInvocation(
            DbContext.FunctionApps,
            DbContext.FunctionInvocations,
            DbContext.FunctionTimerStates,
            race.RunAsync,
            Services.GetRequiredService<AppendTenantAuditRecord>()).InvokeAsync(
            Data.TenantId,
            appId,
            invocationId,
            new AuditUserActor(Ada.UserId, Ada.Email),
            _now.AddSeconds(2));
        Assert.Equal(2, race.Attempts);
        return outcome;
    }

    /// <summary>What the scheduler does when the next time of the timer has come.</summary>
    private async Task PlannedRunAsync(FunctionTimerState timer)
    {
        var dueAtUtc = timer.NextOccurrenceUtc.AddSeconds(1);
        var lease = FunctionExecutionLease.Create("scheduler", "lease", dueAtUtc, dueAtUtc.AddMinutes(1));
        var claimed = await DbContext.FunctionTimerStates.FindOneAndUpdateAsync<FunctionTimerState>(
            candidate => candidate.Id == timer.Id,
            Builders<FunctionTimerState>.Update.Set(candidate => candidate.Lease, lease),
            new FindOneAndUpdateOptions<FunctionTimerState> { ReturnDocument = ReturnDocument.After });
        await new MongoMaterializeFunctionTimerOccurrence(
            new MongoRunTransaction(Fixture.Client),
            DbContext.FunctionTimerStates,
            DbContext.FunctionInvocations,
            DbContext.FunctionMeterEvents,
            new FixedTimeProvider(dueAtUtc)).InvokeAsync(claimed);
    }

    private async Task FailAsync(string invocationId)
    {
        var run = await DbContext.FunctionInvocations.Find(candidate => candidate.Id == invocationId).SingleAsync();
        await DbContext.FunctionInvocations.ReplaceOneAsync(
            candidate => candidate.Id == invocationId,
            run.AcquireDispatchLease("dispatcher", "lease", _now, _now.AddMinutes(5))
                .Fail(
                    "lease",
                    FunctionInvocationError.Create("failed", "Failed.", retryable: false),
                    _now.AddSeconds(1)));
    }

    private async Task FinishAsync(string invocationId)
    {
        var run = await DbContext.FunctionInvocations.Find(candidate => candidate.Id == invocationId).SingleAsync();
        await DbContext.FunctionInvocations.ReplaceOneAsync(
            candidate => candidate.Id == invocationId,
            run.AcquireDispatchLease("dispatcher", "lease", _now, _now.AddMinutes(5))
                .MarkRunning("lease", _now)
                .Succeed("lease", _now.AddSeconds(1)));
    }

    private Task<List<FunctionInvocation>> RunsAsync(string appId) =>
        DbContext.FunctionInvocations.Find(run => run.FunctionAppId == appId).ToListAsync();

    private Task<FunctionTimerState> TimerAsync(string appId) =>
        DbContext.FunctionTimerStates.Find(timer => timer.FunctionAppId == appId).SingleAsync();

    private Task<long> AdmittedAsync(string appId) => DbContext.FunctionMeterEvents.CountDocumentsAsync(meter =>
        meter.FunctionAppId == appId && meter.Phase == FunctionMeterEventPhase.Admitted);

    private async Task PromoteAsync(string appId, string revisionId)
    {
        (await Services.GetRequiredService<MarkFunctionRevisionReady>()(Data.TenantId, appId, revisionId))
            .RequireLifecycleSuccess();
        (await Services.GetRequiredService<PromoteFunctionRevision>()(Data.TenantId, appId, revisionId))
            .RequireLifecycleSuccess();
    }

    private async Task<(string AppId, string RevisionId, FunctionTimerState Timer)> CreatePromotedAppAsync(
        TimerConcurrencyPolicy policy)
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var created = (await Mediator.Send(
            new CreateFunctionApp(
                Data.TenantId,
                "timer-functions",
                $"timers-{Data.TenantId}",
                group.Name,
                Spec(policy, "v1"),
                []))).RequireCreated();
        await PromoteAsync(created.FunctionAppId, created.RevisionId);
        return (created.FunctionAppId, created.RevisionId, await TimerAsync(created.FunctionAppId));
    }

    private static FunctionAppSpec Spec(TimerConcurrencyPolicy policy, string tag) => new(
        new FunctionImageRequest("registry.example", "team/functions", tag),
        new FunctionAppConfiguration(
            ImmutableDictionary<string, string>.Empty,
            ImmutableDictionary<string, FunctionSecretKey>.Empty),
        new FunctionResources(new FunctionResourceValues(100, 128), new FunctionResourceValues(500, 512)),
        new FunctionScalingPolicy(0, 5, 4, 8, 60, 30),
        [
            new FunctionHandlerRequest(
                "cleanup",
                1,
                new TimerFunctionTriggerRequest(
                    "*/5 * * * *",
                    policy,
                    TimerMisfirePolicy.FireOnce,
                    new FunctionRetryPolicy(3, [5, 30]))),
            new FunctionHandlerRequest(
                "status",
                1,
                new HttpFunctionTriggerRequest("status", ["GET"], FunctionExposure.Internal)),
        ]);

    private static string Started(StartFunctionInvocationOutcome outcome) => outcome switch
    {
        StartedFunctionInvocation started => started.InvocationId,
        StartFunctionInvocationError error => throw new InvalidOperationException($"The start was refused: {error}"),
    };

    private static object? RetryRefusal(PersistRetriedFunctionInvocationOutcome outcome) => outcome switch
    {
        FunctionInvocationManualRetry => null,
        RetryFunctionInvocationError error => error.Value,
    };

    private static object Refusal(StartFunctionInvocationOutcome outcome) => outcome switch
    {
        StartFunctionInvocationError error => error.Value!,
        StartedFunctionInvocation started => throw new InvalidOperationException($"{started.InvocationId} started."),
    };

    /// <summary>Lets something faster commit after the first attempt of a transaction has its snapshot.</summary>
    private sealed class Race<TOutcome>(
        FunctionInvocationStartTests test,
        string appId,
        Func<Task> faster
    )
        where TOutcome : notnull
    {
        public int Attempts { get; private set; }

        public Task<TOutcome> RunAsync(
            Func<MongoTransactionContext<TOutcome>, CancellationToken, Task<MongoTransactionDecision<TOutcome>>>
                operation,
            CancellationToken cancellationToken = default) =>
            new MongoRunTransaction(test.Fixture.Client).InvokeOutcomeAsync<TOutcome>(
                async (transaction, ct) =>
                {
                    if (++Attempts == 1)
                    {
                        await test.DbContext
                            .FunctionApps
                            .Find(transaction.Session, app => app.Id == appId)
                            .SingleAsync(ct);
                        await faster();
                    }

                    return await operation(transaction, ct);
                },
                cancellationToken);
    }

    private sealed class FixedTimeProvider(
        DateTimeOffset now
    ) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
