// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Telemetry.Domain;
using Xunit;

namespace Pole.Features.Telemetry.Tests;

public sealed class TelemetryExporterScheduleTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>A full turn has just ended, and the last rollout is long ago.</summary>
    private static readonly TelemetryExporterSchedule Idle =
        TelemetryExporterSchedule.Initial.Claim(Start).CompleteFull(null, false, true, Start);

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
        var changed = Enumerable.Range(0, 60)
            .Aggregate(Idle, (schedule, second) => schedule.Change(false, At(second)));

        Assert.Equal(TelemetryExporterTurn.None, changed.DueAt(At(59)));
        Assert.Equal(TelemetryExporterTurn.Full, changed.DueAt(At(60)));
    }

    [Fact]
    public void Two_minutes_pass_between_rollouts_and_the_pods_are_watched_meanwhile()
    {
        var rolledOut = Idle.Claim(At(0)).CompleteFull(null, true, false, At(0)).Change(false, At(1));

        Assert.Equal(TelemetryExporterTurn.None, rolledOut.DueAt(At(9)));
        Assert.Equal(TelemetryExporterTurn.Observe, rolledOut.DueAt(At(10)));
        var observed = rolledOut.Claim(At(10)).CompleteObservation(true, At(11));
        Assert.Equal(TelemetryExporterTurn.None, observed.DueAt(At(119)));
        Assert.Equal(TelemetryExporterTurn.Full, observed.DueAt(At(120)));
    }

    [Fact]
    public void A_revoked_credential_waits_for_nothing_but_the_current_turn()
    {
        var rolledOut = Idle.Claim(At(0)).CompleteFull(null, true, false, At(0));

        var revoked = rolledOut.Change(true, At(1)).Change(false, At(2));
        Assert.Equal(TelemetryExporterTurn.Full, revoked.DueAt(At(2)));
        Assert.Equal(TelemetryExporterTurn.None, rolledOut.Claim(At(1)).Change(true, At(2)).DueAt(At(3)));
    }

    [Fact]
    public void A_change_during_a_turn_is_not_lost()
    {
        var begun = Idle.Change(true, At(0));
        var during = begun.Claim(At(1)).Change(true, At(2));

        Assert.Null(begun.Claim(At(1)).CompleteFull(begun.Changes, true, true, At(3)).Changes);
        Assert.Equal(
            TelemetryExporterTurn.Full,
            during.CompleteFull(begun.Changes, true, true, At(3)).DueAt(At(3)));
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
