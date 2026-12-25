// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using Pole.Features.Functions.Domain;
using Xunit;

namespace Pole.Features.Functions.Tests;

public sealed class FunctionDurableExecutionDomainTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-07-18T10:00:00Z");

    [Fact]
    public void Timer_state_pins_revision_and_advances_only_under_its_active_lease()
    {
        var timer = CreateTimer();
        var leased = timer.AcquireLease("scheduler-1", "lease-1", Now, Now.AddSeconds(30));
        var advanced = leased.Advance("lease-1", Now.AddMinutes(10), Now.AddSeconds(2));

        Assert.True(timer.HasValidState());
        Assert.Equal("revision-1", timer.RevisionId);
        Assert.Equal(3, timer.ScheduleVersion);
        Assert.Equal(FunctionTimerState.UtcTimeZone, timer.TimeZone);
        Assert.Null(advanced.Lease);
        Assert.Equal(Now.AddMinutes(10), advanced.NextOccurrenceUtc);
        Assert.Throws<InvalidOperationException>(() => leased.Advance(
            "another-lease",
            Now.AddMinutes(10),
            Now.AddSeconds(2)));
        Assert.Throws<InvalidOperationException>(() => leased.Advance(
            "lease-1",
            Now.AddMinutes(10),
            Now.AddMinutes(1)));
    }

    [Fact]
    public void Timer_reconcile_is_idempotent_but_rejects_version_reuse_with_different_configuration()
    {
        var timer = CreateTimer();
        var unchanged = timer.Reconcile(
            timer.RevisionId,
            timer.HandlerName,
            timer.Cron,
            timer.ScheduleVersion,
            timer.ConcurrencyPolicy,
            timer.MisfirePolicy,
            timer.Retry,
            timer.NextOccurrenceUtc,
            Now.AddSeconds(1));

        Assert.Equal(timer.Id, unchanged.Id);
        var repinned = timer.Reconcile(
            "revision-2",
            timer.HandlerName,
            timer.Cron,
            timer.ScheduleVersion,
            timer.ConcurrencyPolicy,
            timer.MisfirePolicy,
            new FunctionRetryPolicy(4, [5, 30, 60]),
            timer.NextOccurrenceUtc,
            Now.AddSeconds(1));
        Assert.Equal("revision-2", repinned.RevisionId);
        Assert.Equal(4, repinned.Retry.MaxAttempts);
        Assert.Throws<InvalidOperationException>(() => timer.Reconcile(
            timer.RevisionId,
            timer.HandlerName,
            "*/10 * * * *",
            timer.ScheduleVersion,
            timer.ConcurrencyPolicy,
            timer.MisfirePolicy,
            timer.Retry,
            timer.NextOccurrenceUtc,
            Now.AddSeconds(1)));
    }

    [Fact]
    public void Invocation_retry_keeps_logical_identity_and_increments_attempt_when_due()
    {
        var invocation = CreateInvocation();
        var dispatching = invocation.AcquireDispatchLease("dispatcher-1", "lease-1", Now, Now.AddMinutes(1));
        var running = dispatching.MarkRunning("lease-1", Now.AddSeconds(1));
        var retryAt = Now.AddSeconds(10);
        var retrying = running.ScheduleRetry(
            "lease-1",
            retryAt,
            FunctionInvocationError.Create("temporary", "Try again.", retryable: true),
            Now.AddSeconds(2));

        Assert.Equal(invocation.Id, retrying.Id);
        Assert.Equal(1, retrying.AttemptNumber);
        Assert.Equal(FunctionInvocationState.RetryScheduled, retrying.State);
        Assert.True(retrying.State.IsNonTerminal());
        Assert.True(retrying.HasValidState());
        Assert.Throws<InvalidOperationException>(() => retrying.AcquireDispatchLease(
            "dispatcher-2",
            "lease-2",
            Now.AddSeconds(5),
            Now.AddMinutes(1)));

        var secondAttempt = retrying.AcquireDispatchLease("dispatcher-2", "lease-2", retryAt, retryAt.AddMinutes(1));

        Assert.Equal(2, secondAttempt.AttemptNumber);
        Assert.Equal(FunctionInvocationState.Dispatching, secondAttempt.State);
        Assert.True(secondAttempt.HasValidState());
    }

    [Fact]
    public void Deferred_pre_start_dispatch_preserves_attempt_number_and_due_time()
    {
        var invocation = CreateInvocation();
        var dispatching = invocation.AcquireDispatchLease("dispatcher-1", "lease-1", Now, Now.AddMinutes(1));
        var retryAt = Now.AddSeconds(10);
        var deferred = dispatching.DeferDispatch(
            "lease-1",
            retryAt,
            FunctionInvocationError.Create("coordination_unavailable", "Try dispatching again.", retryable: true),
            Now.AddSeconds(1));

        Assert.Equal(FunctionInvocationState.Pending, deferred.State);
        Assert.Equal(1, deferred.AttemptNumber);
        Assert.Equal(retryAt, deferred.NextAttemptAtUtc);
        Assert.True(deferred.HasValidState());
        Assert.Throws<InvalidOperationException>(() => deferred.AcquireDispatchLease(
            "dispatcher-2",
            "lease-2",
            Now.AddSeconds(5),
            Now.AddMinutes(1)));

        var redispatched = deferred.AcquireDispatchLease("dispatcher-2", "lease-2", retryAt, retryAt.AddMinutes(1));

        Assert.Equal(1, redispatched.AttemptNumber);
        Assert.Equal(FunctionInvocationState.Dispatching, redispatched.State);
    }

    [Fact]
    public void Dispatch_lease_can_be_renewed_before_cold_activation_and_execution()
    {
        var dispatching = CreateInvocation().AcquireDispatchLease("dispatcher-1", "lease-1", Now, Now.AddSeconds(30));

        var renewed = dispatching.RenewDispatchLease("lease-1", Now.AddSeconds(20), Now.AddMinutes(2));

        Assert.Equal(Now.AddMinutes(2), renewed.Lease?.ExpiresAtUtc);
        Assert.Equal(Now.AddSeconds(20), renewed.UpdatedAtUtc);
        Assert.True(renewed.HasValidState());
        Assert.Throws<InvalidOperationException>(() => dispatching.MarkRunning("lease-1", Now.AddSeconds(40)));
        Assert.Equal(FunctionInvocationState.Running, renewed.MarkRunning("lease-1", Now.AddSeconds(40)).State);
    }

    [Fact]
    public void Invocation_requires_lease_ownership_and_terminal_states_cannot_be_redispatched()
    {
        var running = CreateInvocation()
            .AcquireDispatchLease("dispatcher-1", "lease-1", Now, Now.AddMinutes(1))
            .MarkRunning("lease-1", Now.AddSeconds(1));

        Assert.Throws<InvalidOperationException>(() => running.Succeed("lease-2", Now.AddSeconds(2)));

        var succeeded = running.Succeed("lease-1", Now.AddSeconds(2));

        Assert.True(succeeded.State.IsTerminal());
        Assert.False(succeeded.State.IsNonTerminal());
        Assert.True(succeeded.HasValidState());
        Assert.Throws<InvalidOperationException>(() => succeeded.AcquireDispatchLease(
            "dispatcher-2",
            "lease-2",
            Now.AddSeconds(3),
            Now.AddMinutes(1)));
    }

    public static TheoryData<FunctionInvocationState> EveryInvocationState() =>
        new(Enum.GetValues<FunctionInvocationState>());

    [Theory]
    [MemberData(nameof(EveryInvocationState))]
    public void Invocation_expires_exactly_when_it_is_finished(FunctionInvocationState state)
    {
        var finishedAtUtc = Now.AddSeconds(2);

        var invocation = InvocationIn(state, finishedAtUtc);

        Assert.Equal(state, invocation.State);
        Assert.True(invocation.HasValidState());
        Assert.Equal(state.IsTerminal(), invocation.CompletedAtUtc is not null);
        Assert.Equal(state.IsTerminal() ? finishedAtUtc.AddDays(7).UtcDateTime : null, invocation.ExpiresAtUtc);
        Assert.Equal(
            state.IsTerminal() ? BsonType.DateTime : BsonType.Null,
            invocation.ToBsonDocument()[nameof(FunctionInvocation.ExpiresAtUtc)].BsonType);
    }

    [Fact]
    public void Lost_last_attempt_expires_and_a_lost_earlier_attempt_does_not()
    {
        var error = FunctionInvocationError.Create("attempt_lease_expired", "Lost.", retryable: true);
        var recoveredAtUtc = Now.AddMinutes(2);
        var earlier = InvocationIn(FunctionInvocationState.Running, Now);
        var last = earlier with { AttemptNumber = earlier.Retry.MaxAttempts };

        Assert.Null(earlier.RecoverExpiredAttempt(error, recoveredAtUtc, recoveredAtUtc).ExpiresAtUtc);
        Assert.Equal(
            recoveredAtUtc.AddDays(7).UtcDateTime,
            last.RecoverExpiredAttempt(error, recoveredAtUtc, recoveredAtUtc).ExpiresAtUtc);
    }

    [Fact]
    public void Manual_retry_clears_the_expiry_until_the_invocation_finishes_again()
    {
        var retryAtUtc = Now.AddDays(6);
        var retried = InvocationIn(FunctionInvocationState.Failed, Now.AddSeconds(2)).RetryManually(retryAtUtc);
        var running = retried.AcquireDispatchLease("dispatcher-1", "lease-2", retryAtUtc, retryAtUtc.AddMinutes(1))
            .MarkRunning("lease-2", retryAtUtc.AddSeconds(1));
        var finishedAgain = running.Succeed("lease-2", retryAtUtc.AddSeconds(2));

        Assert.Null(retried.ExpiresAtUtc);
        Assert.Null(running.ExpiresAtUtc);
        Assert.Equal(retryAtUtc.AddSeconds(2).AddDays(7).UtcDateTime, finishedAgain.ExpiresAtUtc);
    }

    [Fact]
    public void Expiry_counts_from_the_lease_when_the_clock_of_the_pod_is_behind()
    {
        var completedByPodAtUtc = Now.AddDays(-30);

        var succeeded = InvocationIn(FunctionInvocationState.Running, Now).Succeed("lease-1", completedByPodAtUtc);

        Assert.Equal(completedByPodAtUtc, succeeded.CompletedAtUtc);
        Assert.Equal(Now.AddDays(7).UtcDateTime, succeeded.ExpiresAtUtc);
    }

    [Fact]
    public void Invocation_identity_is_deterministic_for_one_scheduled_occurrence()
    {
        var first = CreateInvocation();
        var replay = CreateInvocation();
        var nextOccurrence = FunctionInvocation.CreateTimer(
            "tenant-1",
            "app-1",
            "revision-1",
            "trigger-1",
            "cleanup",
            3,
            Now.AddMinutes(6),
            new FunctionRetryPolicy(3, [5, 30]),
            Now);

        Assert.Equal(first.Id, replay.Id);
        Assert.NotEqual(first.Id, nextOccurrence.Id);
    }

    [Fact]
    public void Meter_events_are_deterministic_per_attempt_and_phase()
    {
        var running = CreateInvocation()
            .AcquireDispatchLease("dispatcher-1", "lease-1", Now, Now.AddMinutes(1))
            .MarkRunning("lease-1", Now.AddSeconds(1));
        var first = FunctionMeterEvent.Started(running, Now.AddSeconds(1));
        var replay = FunctionMeterEvent.Started(running, Now.AddSeconds(2));
        var succeeded = running.Succeed("lease-1", Now.AddSeconds(3));
        var completed = FunctionMeterEvent.Completed(
            succeeded,
            FunctionMeterOutcome.Succeeded,
            executionDurationMilliseconds: 2_000,
            Now.AddSeconds(3));

        Assert.Equal(first.Id, replay.Id);
        Assert.NotEqual(first.Id, completed.Id);
        Assert.Equal(FunctionMeterTriggerKind.Timer, completed.TriggerKind);
        Assert.DoesNotContain("tenant-1", completed.Id, StringComparison.Ordinal);
        Assert.NotEqual(FunctionMeterEvent.Admitted(running, Now).Id, first.Id);
    }

    [Fact]
    public void Usage_bucket_preserves_dimensions_and_counts_started_and_completed_events()
    {
        var running = CreateInvocation()
            .AcquireDispatchLease("dispatcher-1", "lease-1", Now, Now.AddMinutes(1))
            .MarkRunning("lease-1", Now.AddSeconds(1));
        var started = FunctionMeterEvent.Started(running, Now.AddSeconds(1));
        var admitted = FunctionMeterEvent.Admitted(running, Now);
        var succeeded = running.Succeed("lease-1", Now.AddSeconds(3));
        var completed = FunctionMeterEvent.Completed(
            succeeded,
            FunctionMeterOutcome.Succeeded,
            executionDurationMilliseconds: 2_000,
            Now.AddSeconds(3));
        var bucket = FunctionUsageBucket.Create(started.Dimensions, FunctionUsageBucket.ToHour(started.OccurredAtUtc));

        var usage = bucket.Apply(admitted).Apply(started).Apply(completed);

        Assert.Equal(started.Dimensions.TenantId, usage.TenantId);
        Assert.Equal(started.Dimensions.FunctionAppId, usage.FunctionAppId);
        Assert.Equal(started.Dimensions.RevisionId, usage.RevisionId);
        Assert.Equal(started.Dimensions.TriggerId, usage.TriggerId);
        Assert.Equal(started.Dimensions.HandlerName, usage.HandlerName);
        Assert.Equal(1, usage.InvocationCount);
        Assert.Equal(1, usage.AttemptCount);
        Assert.Equal(1, usage.SucceededAttemptCount);
        Assert.Equal(0, usage.FailedAttemptCount);
        Assert.Equal(2_000, usage.ExecutionDurationMilliseconds);
    }

    [Fact]
    public void Utc_boundaries_are_enforced_by_factories()
    {
        var nonUtc = new DateTimeOffset(2026, 7, 18, 12, 0, 0, TimeSpan.FromHours(2));

        Assert.Throws<ArgumentException>(() => FunctionInvocation.CreateTimer(
            "tenant-1",
            "app-1",
            "revision-1",
            "trigger-1",
            "cleanup",
            3,
            nonUtc,
            new FunctionRetryPolicy(3, [5, 30]),
            Now));
        Assert.Throws<ArgumentOutOfRangeException>(() => FunctionUsageBucket.Create(
            new FunctionMeterDimensions(
                "tenant-1",
                "app-1",
                "revision-1",
                "trigger-1",
                "cleanup",
                FunctionMeterTriggerKind.Timer),
            Now.AddMinutes(1)));
    }

    [Fact]
    public void Meter_event_exposes_a_bson_date_for_ttl_retention()
    {
        var meter = FunctionMeterEvent.Admitted(CreateInvocation(), Now);

        var document = meter.ToBsonDocument();

        Assert.Equal(BsonType.DateTime, document[nameof(FunctionMeterEvent.OccurredAtUtcDateTime)].BsonType);
        Assert.Equal(Now.UtcDateTime, meter.OccurredAtUtcDateTime);
    }

    private static FunctionInvocation InvocationIn(FunctionInvocationState state, DateTimeOffset atUtc)
    {
        var pending = CreateInvocation();
        var dispatching = pending.AcquireDispatchLease("dispatcher-1", "lease-1", Now, Now.AddMinutes(1));
        var running = dispatching.MarkRunning("lease-1", Now.AddSeconds(1));
        var error = FunctionInvocationError.Create("test", "Test.", retryable: true);
        return state switch
        {
            FunctionInvocationState.Pending => pending,
            FunctionInvocationState.Dispatching => dispatching,
            FunctionInvocationState.Running => running,
            FunctionInvocationState.RetryScheduled => running.ScheduleRetry(
                "lease-1",
                atUtc.AddSeconds(5),
                error,
                atUtc),
            FunctionInvocationState.Succeeded => running.Succeed("lease-1", atUtc),
            FunctionInvocationState.Failed => running.Fail("lease-1", error, atUtc),
            FunctionInvocationState.Skipped => pending.Skip(error, atUtc),
            FunctionInvocationState.Cancelled => running.Cancel(error, atUtc),
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Add the new state to this test."),
        };
    }

    private static FunctionTimerState CreateTimer() => FunctionTimerState.Create(
        "tenant-1",
        "app-1",
        "revision-1",
        "trigger-1",
        "cleanup",
        "*/5 * * * *",
        3,
        TimerConcurrencyPolicy.Forbid,
        TimerMisfirePolicy.FireOnce,
        new FunctionRetryPolicy(3, [5, 30]),
        Now.AddMinutes(5),
        Now);

    private static FunctionInvocation CreateInvocation() => FunctionInvocation.CreateTimer(
        "tenant-1",
        "app-1",
        "revision-1",
        "trigger-1",
        "cleanup",
        3,
        Now.AddMinutes(5),
        new FunctionRetryPolicy(3, [5, 30]),
        Now);
}
