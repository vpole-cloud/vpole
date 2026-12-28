// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Telemetry.Domain;

namespace Pole.Features.Telemetry.Application.Common;

public enum TelemetryDeliveryStateKind
{
    /// <summary>No service has chosen the destination.</summary>
    NotUsed,

    NoData,
    Delivering,
    Failing,
}

/// <param name="State">The state of the signal.</param>
/// <param name="Reason">Only with <see cref="TelemetryDeliveryStateKind.Failing" />, and only for a visible destination.</param>
/// <param name="SinceUtc">When this state began. Null without data.</param>
/// <param name="LastAcceptedAtUtc">When the destination last took data of this signal.</param>
public sealed record TelemetrySignalStateDto(
    TelemetryDeliveryStateKind State,
    TelemetryDeliveryReason? Reason,
    DateTime? SinceUtc,
    DateTime? LastAcceptedAtUtc
);

/// <param name="State">Failing when one signal fails, else delivering when one is delivered.</param>
/// <param name="Reason">The reason of the signal that has failed for the longest time.</param>
/// <param name="SinceUtc">When this state began. Null without data.</param>
/// <param name="CheckedAtUtc">The last time that vPole read the exporter or found it stopped. Null before the first time.</param>
/// <param name="Logs">Null when no service sends logs there.</param>
/// <param name="Metrics">Null when no service sends metrics there.</param>
/// <param name="Traces">Null when no service sends traces there.</param>
public sealed record TelemetryDeliveryStateDto(
    TelemetryDeliveryStateKind State,
    TelemetryDeliveryReason? Reason,
    DateTime? SinceUtc,
    DateTime? CheckedAtUtc,
    TelemetrySignalStateDto? Logs,
    TelemetrySignalStateDto? Metrics,
    TelemetrySignalStateDto? Traces
)
{
    public static TelemetryDeliveryStateDto From(
        TelemetrySignals used,
        TelemetryDestinationDelivery? delivery,
        TelemetryDeliveryCheckpoint exporter)
    {
        var current = exporter.StoppedSinceUtc is { } since
            ? (delivery ?? TelemetryDestinationDelivery.Create("", "")).Stop(
                TelemetryDeliveryReason.CollectorUnavailable,
                since)
            : delivery;
        var logs = used.Logs ? Signal(current?.Logs) : null;
        var metrics = used.Metrics ? Signal(current?.Metrics) : null;
        var traces = used.Traces ? Signal(current?.Traces) : null;
        var leading = new[] { logs, metrics, traces }.OfType<TelemetrySignalStateDto>()
            .OrderByDescending(signal => signal.State)
            .ThenBy(signal => signal.SinceUtc)
            .FirstOrDefault();
        return new TelemetryDeliveryStateDto(
            leading?.State ?? TelemetryDeliveryStateKind.NotUsed,
            leading?.Reason,
            leading?.SinceUtc,
            exporter.CheckedAtUtc,
            logs,
            metrics,
            traces);
    }

    /// <summary>For who may see the service, but not the destination.</summary>
    public TelemetryDeliveryStateDto WithoutReason()
    {
        return this with { Reason = null, Logs = Hide(Logs), Metrics = Hide(Metrics), Traces = Hide(Traces) };

        static TelemetrySignalStateDto? Hide(TelemetrySignalStateDto? signal) =>
            signal is null ? null : signal with { Reason = null };
    }

    private static TelemetrySignalStateDto Signal(SignalDelivery? delivery) => delivery is null
        ? new TelemetrySignalStateDto(TelemetryDeliveryStateKind.NoData, null, null, null)
        : new TelemetrySignalStateDto(
            delivery.Status switch
            {
                TelemetryDeliveryStatus.Delivering => TelemetryDeliveryStateKind.Delivering,
                TelemetryDeliveryStatus.Failing => TelemetryDeliveryStateKind.Failing,
                _ => TelemetryDeliveryStateKind.NoData,
            },
            delivery.Reason,
            delivery.SinceUtc,
            delivery.LastAcceptedAtUtc);
}
