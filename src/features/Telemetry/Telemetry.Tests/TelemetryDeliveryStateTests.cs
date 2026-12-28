// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Telemetry.Domain;
using Xunit;

namespace Pole.Features.Telemetry.Tests;

public sealed class TelemetryDeliveryStateTests
{
    private const TelemetryDeliveryStatus Failing = TelemetryDeliveryStatus.Failing;
    private const TelemetryDeliveryStatus Delivering = TelemetryDeliveryStatus.Delivering;
    private static readonly DateTime Start = new(2026, 12, 28, 10, 0, 0, DateTimeKind.Utc);
    private static readonly SignalDeliveryObservation Nothing = new(false, false, false, null);
    private static readonly SignalDeliveryObservation Delivered = new(true, false, false, null);

    [Fact]
    public void A_state_changes_only_with_evidence()
    {
        var state = SignalDelivery.NoData.Observe(Nothing, At(0));
        Assert.Equal(SignalDelivery.NoData, state);

        state = state.Observe(Delivered, At(30)).Observe(Delivered, At(60)).Observe(Nothing, At(9_000));
        Assert.Equal((Delivering, At(30), At(60)), (state.Status, state.SinceUtc, state.LastAcceptedAtUtc));

        state = state.Observe(Lost(TelemetryDeliveryReason.CredentialsRejected), At(9_030));
        Assert.Equal((Failing, At(9_030), At(60)), (state.Status, state.SinceUtc, state.LastAcceptedAtUtc));
        Assert.Equal(state, state.Observe(Nothing, At(90_000)));

        // Another reason is the same failure.
        state = state.Observe(Lost(TelemetryDeliveryReason.NoAnswer), At(90_030));
        Assert.Equal((TelemetryDeliveryReason.NoAnswer, At(9_030)), (state.Reason, state.SinceUtc));

        state = state.Observe(Delivered, At(90_060));
        Assert.Equal((Delivering, null, At(90_060)), (state.Status, state.Reason, state.SinceUtc));
    }

    [Fact]
    public void A_short_error_is_no_failure()
    {
        var delivering = SignalDelivery.NoData.Observe(Delivered, At(0));
        var state = delivering.Observe(Retried, At(30)).Observe(Nothing, At(60)).Observe(Retried, At(90));
        Assert.Equal((Delivering, null, At(0)), (state.Status, state.Reason, state.SinceUtc));
        Assert.Equal(delivering with { LastAcceptedAtUtc = At(119) }, state.Observe(Delivered, At(119)));

        // The exporter can be silent between two attempts. The failure began with the first one.
        state = state.Observe(Nothing, At(120));
        Assert.Equal(Delivering, state.Status);
        state = state.Observe(Retried, At(150));
        Assert.Equal(
            (Failing, TelemetryDeliveryReason.DestinationError, At(30)),
            (state.Status, state.Reason, state.SinceUtc));

        // A pod can stop before it reports a delivery. Two errors with hours between them are two short ones.
        state = delivering.Observe(Retried, At(30)).Observe(Nothing, At(60)).Observe(Retried, At(9_000));
        Assert.Equal((Delivering, At(0)), (state.Status, state.SinceUtc));
    }

    [Fact]
    public void Lost_data_counts_more_than_a_delivery()
    {
        var state = SignalDelivery.NoData.Observe(
            Lost(TelemetryDeliveryReason.RateLimited) with { Delivered = true },
            At(0));

        Assert.Equal(
            (Failing, TelemetryDeliveryReason.RateLimited, At(0)),
            (state.Status, state.Reason, state.LastAcceptedAtUtc));
    }

    [Fact]
    public void A_full_queue_keeps_the_reason_that_filled_it()
    {
        var full = Lost(null);

        Assert.Equal(TelemetryDeliveryReason.Unknown, SignalDelivery.NoData.Observe(full, At(0)).Reason);
        var state = SignalDelivery.NoData.Observe(Retried, At(0)).Observe(full, At(30)).Observe(full, At(60));
        Assert.Equal((Failing, TelemetryDeliveryReason.DestinationError), (state.Status, state.Reason));
    }

    [Fact]
    public void Other_settings_begin_without_a_state()
    {
        var refused = Lost(TelemetryDeliveryReason.CredentialsRejected);
        var before = TelemetryDestinationDelivery.Create("id", "tenant").Observe(4, refused, Delivered, null, At(0));
        Assert.Equal((Failing, Delivering, null), (before.Logs?.Status, before.Metrics?.Status, before.Traces));

        Assert.Equal(before, before.Observe(4, Nothing, Nothing, null, At(30)));
        // Nobody sends metrics any more, and the first traces are on their way.
        var after = before.Observe(5, Nothing, null, Nothing, At(30));
        Assert.Equal((SignalDelivery.NoData, null, SignalDelivery.NoData), (after.Logs, after.Metrics, after.Traces));

        var stopped = before.Stop(TelemetryDeliveryReason.SecretNotReadable, At(60));
        Assert.Equal((At(0), At(60)), (stopped.Logs!.SinceUtc, stopped.Metrics!.SinceUtc));
        Assert.All(
            [stopped.Logs, stopped.Metrics, stopped.Traces],
            signal => Assert.Equal(TelemetryDeliveryReason.SecretNotReadable, signal!.Reason));
        Assert.Equal(stopped, stopped.Stop(TelemetryDeliveryReason.SecretNotReadable, At(90)));
        // The access is back with the settings that the exporter had before.
        Assert.Equal(SignalDelivery.NoData, stopped.Observe(4, Nothing, null, null, At(120)).Logs);
    }

    [Fact]
    public void Dropped_data_is_forgotten_an_hour_after_the_last_time()
    {
        var signal = DroppedSignal.Add(DroppedSignal.Add(null, 5, At(0)), 2, At(60));
        Assert.Equal(new DroppedSignal(7, At(0), At(60)), signal);

        var dropped = new DroppedSignals(signal, null, DroppedSignal.Add(null, 1, At(600)));
        Assert.Equal(dropped, dropped.At(At(3_659)));
        Assert.Equal(dropped with { Logs = null }, dropped.At(At(3_660)));
        Assert.False(dropped.At(At(4_200)).HasAny);
    }

    private static SignalDeliveryObservation Retried { get; } = new(
        false,
        false,
        true,
        TelemetryDeliveryReason.DestinationError);

    private static SignalDeliveryObservation Lost(TelemetryDeliveryReason? reason) => new(false, true, false, reason);

    private static DateTime At(int seconds) => Start.AddSeconds(seconds);
}
