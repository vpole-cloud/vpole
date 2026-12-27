// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Telemetry.Domain;
using Xunit;

namespace Pole.Features.Telemetry.Tests;

public sealed class TelemetryExporterScheduleTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>A full turn has just ended, and the last rollout is long ago.</summary>
    private static readonly TelemetryExporterSchedule Idle = TelemetryExporterSchedule.Initial
        .Claim(Start)
        .CompleteFull(null, false, true, Start);

    [Fact]
    public void A_new_installation_is_compared_at_once_and_then_every_five_minutes()
    {
        Assert.Equal(TelemetryExporterTurn.Full, TelemetryExporterSchedule.Initial.DueAt(Start));
        Assert.Equal(TelemetryExporterTurn.None, Idle.DueAt(At(299)));
        Assert.Equal(TelemetryExporterTurn.Full, Idle.DueAt(At(300)));
    }

    [Fact]
    public void A_change_waits_ten_seconds_for_the_next_one()
    {
        var changed = Idle.Change(false, At(0));

        Assert.Equal(TelemetryExporterTurn.None, changed.DueAt(At(9)));
        Assert.Equal(TelemetryExporterTurn.Full, changed.DueAt(At(10)));
        Assert.Equal(TelemetryExporterTurn.None, changed.Change(false, At(9)).DueAt(At(18)));
    }

    [Fact]
    public void Changes_that_never_pause_wait_for_a_minute_at_most()
    {
        var changed = Enumerable.Range(0, 60).Aggregate(Idle, (schedule, second) => schedule.Change(false, At(second)));

        Assert.Equal(TelemetryExporterTurn.None, changed.DueAt(At(59)));
        Assert.Equal(TelemetryExporterTurn.Full, changed.DueAt(At(60)));
    }

    [Fact]
    public void Two_minutes_pass_between_rollouts_and_the_pods_are_watched_meanwhile()
    {
        var rolledOut = Idle.Claim(At(0)).CompleteFull(null, true, false, At(0)).Change(false, At(1));

        Assert.Equal(TelemetryExporterTurn.None, rolledOut.DueAt(At(9)));
        Assert.Equal(TelemetryExporterTurn.Observe, rolledOut.DueAt(At(10)));
        var observed = rolledOut.Claim(At(10)).CompleteObservation(false, true, At(11));
        Assert.Equal(TelemetryExporterTurn.None, observed.DueAt(At(119)));
        Assert.Equal(TelemetryExporterTurn.Full, observed.DueAt(At(120)));
    }

    [Fact]
    public void An_urgent_change_waits_only_for_the_current_turn_and_a_rollout()
    {
        Assert.Equal(TelemetryExporterTurn.Full, Idle.Change(true, At(0)).Change(false, At(0)).DueAt(At(0)));
        Assert.Equal(TelemetryExporterTurn.None, Idle.Claim(At(0)).Change(true, At(1)).DueAt(At(2)));

        var rolledOut = Idle.Claim(At(0)).CompleteFull(null, true, false, At(0)).Change(true, At(1));
        var settled = rolledOut.Claim(At(30)).CompleteObservation(false, true, At(30));
        Assert.Equal(TelemetryExporterTurn.None, settled.DueAt(At(59)));
        Assert.Equal(TelemetryExporterTurn.Full, settled.DueAt(At(60)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Changes_without_end_leave_each_revision_five_minutes_to_become_ready(bool urgent)
    {
        var schedule = Idle;
        var rollouts = new List<int>();
        for (var second = 0; second < 1_000; second += 5)
        {
            schedule = schedule.Change(urgent, At(second));
            var turn = schedule.DueAt(At(second));
            if (turn == TelemetryExporterTurn.None)
                continue;
            var claimed = schedule.Claim(At(second));
            if (turn == TelemetryExporterTurn.Full)
                rollouts.Add(second);
            schedule = turn == TelemetryExporterTurn.Full
                ? claimed.CompleteFull(claimed.Changes, true, false, At(second))
                : claimed.CompleteObservation(false, false, At(second));
        }

        Assert.All(rollouts.Zip(rollouts.Skip(1)), pair => Assert.InRange(pair.Second - pair.First, 300, 310));
        Assert.True(rollouts.Count >= 3);
    }

    [Fact]
    public void A_revision_that_replaces_a_broken_one_gets_its_time_too()
    {
        var repaired = Idle.Claim(At(0))
            .CompleteFull(null, true, false, At(0))
            .Claim(At(120))
            .CompleteObservation(true, false, At(120))
            .Change(true, At(121));

        Assert.Equal(TelemetryExporterTurn.Observe, repaired.DueAt(At(300)));
        Assert.Equal(TelemetryExporterTurn.Observe, repaired.DueAt(At(419)));
        Assert.Equal(TelemetryExporterTurn.Full, repaired.DueAt(At(420)));
    }

    [Fact]
    public void A_change_during_a_turn_is_not_lost()
    {
        var begun = Idle.Change(true, At(0));
        var during = begun.Claim(At(1)).Change(true, At(2));

        Assert.Null(begun.Claim(At(1)).CompleteFull(begun.Changes, true, true, At(3)).Changes);
        Assert.Equal(TelemetryExporterTurn.Full, during.CompleteFull(begun.Changes, true, true, At(3)).DueAt(At(63)));
    }

    [Fact]
    public void A_failed_turn_repeats_after_a_pause_and_keeps_its_changes()
    {
        var failed = Idle.Change(true, At(0)).Claim(At(0)).Fail(At(1));

        Assert.Equal(TelemetryExporterTurn.None, failed.DueAt(At(15)));
        Assert.Equal(TelemetryExporterTurn.Full, failed.DueAt(At(16)));
    }

    [Fact]
    public void A_turn_of_a_server_that_disappeared_ends_with_its_lease()
    {
        var claimed = TelemetryExporterSchedule.Initial.Claim(At(0));

        Assert.Equal(TelemetryExporterTurn.None, claimed.DueAt(At(179)));
        Assert.Equal(TelemetryExporterTurn.Full, claimed.DueAt(At(180)));
    }

    private static DateTime At(int seconds) => Start.AddSeconds(seconds);
}
