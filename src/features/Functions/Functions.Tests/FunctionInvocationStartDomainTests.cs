// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Functions.Domain;
using Xunit;

namespace Pole.Features.Functions.Tests;

public sealed class FunctionInvocationStartDomainTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-07-18T10:00:30Z");
    private static readonly FunctionInvocationStarter Ada = new("user-ada", "ada@example.com");

    [Fact]
    public void Start_is_a_pending_run_of_the_timer_at_the_present_time()
    {
        var timer = CreateTimer();

        var run = FunctionInvocation.Start(timer, "key-1", Ada, Now);

        Assert.True(run.HasValidState());
        Assert.Equal(FunctionInvocationState.Pending, run.State);
        Assert.Equal(1, run.AttemptNumber);
        Assert.Equal((timer.RevisionId, timer.TriggerId), (run.RevisionId, run.TriggerId));
        Assert.Equal(timer.Retry, run.Retry);
        Assert.Equal(Now, run.ScheduledForUtc);
        Assert.False(run.IsPastDue);
        Assert.Equal(0, run.MissedOccurrenceCount);
        Assert.Equal(Ada, run.StartedBy);
    }

    [Fact]
    public void Same_key_means_the_same_run_only_for_the_same_handler_of_the_same_function()
    {
        var id = FunctionInvocation.StartedId("tenant-1", "app-1", "cleanup", "key-1");

        Assert.Equal(id, FunctionInvocation.Start(CreateTimer(), "key-1", Ada, Now.AddHours(1)).Id);
        string[] others =
        [
            FunctionInvocation.StartedId("tenant-2", "app-1", "cleanup", "key-1"),
            FunctionInvocation.StartedId("tenant-1", "app-2", "cleanup", "key-1"),
            FunctionInvocation.StartedId("tenant-1", "app-1", "report", "key-1"),
            FunctionInvocation.StartedId("tenant-1", "app-1", "cleanup", "key-2"),
        ];
        Assert.DoesNotContain(id, others);
        Assert.Equal(others.Length, others.Distinct().Count());
        Assert.Throws<ArgumentException>(() => FunctionInvocation.StartedId("tenant-1", "app-1", "cleanup", " "));
    }

    [Fact]
    public void Starter_stays_with_the_run_through_its_attempts_and_a_retry()
    {
        var error = FunctionInvocationError.Create("failed", "Failed.", retryable: true);

        var failed = FunctionInvocation.Start(CreateTimer(), "key-1", Ada, Now)
            .AcquireDispatchLease("dispatcher", "lease-1", Now, Now.AddMinutes(1))
            .MarkRunning("lease-1", Now)
            .ScheduleRetry("lease-1", Now.AddSeconds(5), error, Now)
            .AcquireDispatchLease("dispatcher", "lease-2", Now.AddSeconds(5), Now.AddMinutes(1))
            .Fail("lease-2", error, Now.AddSeconds(6));

        Assert.Equal(Ada, failed.StartedBy);
        Assert.Equal(Ada, failed.RetryManually(Now.AddSeconds(7)).StartedBy);
    }

    [Fact]
    public void Start_at_a_full_minute_leaves_that_time_to_the_schedule()
    {
        var minute = DateTimeOffset.Parse("2026-07-18T10:05:00Z");

        var run = FunctionInvocation.Start(CreateTimer(), "key-1", Ada, minute);

        Assert.Equal(minute.AddTicks(1), run.ScheduledForUtc);
        Assert.Equal(minute, run.CreatedAtUtc);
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
        TimerMisfirePolicy.Skip,
        new FunctionRetryPolicy(3, [5, 30]),
        Now.AddMinutes(5),
        Now.AddMinutes(-5));
}
