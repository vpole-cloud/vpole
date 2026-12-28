// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;

namespace Pole.Features.Telemetry.Contracts;

/// <summary>Why data does not arrive. The answer of a destination is never repeated: it can contain anything.</summary>
public enum TelemetryDeliveryFailure
{
    CredentialsRejected,
    NoAnswer,
    CertificateNotTrusted,

    /// <summary>The name leads only to addresses that are closed for the exporter.</summary>
    AddressNotAllowed,

    SecretNotReadable,
    RateLimited,

    /// <summary>The destination answers, but has an error of its own. The exporter tries again.</summary>
    DestinationError,

    /// <summary>
    ///     A wrong path or protocol, or data that the destination does not take. It can also have taken a part of the data.
    /// </summary>
    RequestRefused,

    /// <summary>The exporter cannot use the header values or the certificate authority. The tenant can correct them.</summary>
    SettingsUnusable,

    /// <summary>Only an administrator can change it. Tenants do not learn the cause.</summary>
    CollectorUnavailable,

    Unknown,
}

/// <param name="ReadUntil">The time of the last log line that was read, by the UID of the pod.</param>
public sealed record TelemetryDeliveryCheck(
    IReadOnlyDictionary<string, DateTime> ReadUntil
);

/// <param name="Delivered">Whether the destination took data.</param>
/// <param name="Lost">Whether data is gone, for example because the queue is full.</param>
/// <param name="Retried">Whether a request failed that the exporter repeats.</param>
/// <param name="Failure">The last known reason of a loss or a retry.</param>
public sealed record TelemetrySignalObservation(
    bool Delivered,
    bool Lost,
    bool Retried,
    TelemetryDeliveryFailure? Failure
);

/// <summary>What the exporter does with a destination.</summary>
public closed record TelemetryDestinationObservation;

/// <param name="Settings">Another number after a change of the endpoint or the credentials.</param>
/// <param name="Logs">Null when the exporter gets no logs for the destination.</param>
/// <param name="Metrics">Null when the exporter gets no metrics for the destination.</param>
/// <param name="Traces">Null when the exporter gets no traces for the destination.</param>
public sealed record RunningTelemetryDestination(
    long Settings,
    TelemetrySignalObservation? Logs,
    TelemetrySignalObservation? Metrics,
    TelemetrySignalObservation? Traces
) : TelemetryDestinationObservation;

/// <summary>The exporter does not run the destination, so its data is dropped.</summary>
public sealed record StoppedTelemetryDestination(
    TelemetryDeliveryFailure Failure
) : TelemetryDestinationObservation;

public enum TelemetrySignalKind
{
    Logs,
    Metrics,
    Traces,
}

/// <summary>OTLP data that the receiver dropped, because it had no header of vPole or another one.</summary>
/// <param name="Sender">Who sent it without the header. Null for data with another header.</param>
/// <param name="Signal">The kind of the data.</param>
/// <param name="Count">Log records, data points or spans.</param>
/// <param name="AtUtc">When the receiver reported it.</param>
public sealed record DroppedTelemetry(
    TelemetrySender? Sender,
    TelemetrySignalKind Signal,
    long Count,
    DateTime AtUtc
);

public sealed record TelemetrySender(
    string TenantId,
    string ResourceId
);

public closed record TelemetryExporterObservation;

/// <summary>There is no exporter, or vPole has stopped it. A rollout or a pod that does not answer is not that.</summary>
public sealed record TelemetryExporterStopped : TelemetryExporterObservation;

/// <summary>The exporter runs, but vPole cannot read what it does, for example without the right to its logs.</summary>
public sealed record TelemetryExporterUnreadable : TelemetryExporterObservation;

/// <param name="ReadUntil">The new positions, only of pods that still exist.</param>
/// <param name="Destinations">Every destination that has senders, by its ID.</param>
/// <param name="Dropped">What the receiver dropped since the last check.</param>
public sealed record TelemetryDeliveryObservation(
    ImmutableDictionary<string, DateTime> ReadUntil,
    ImmutableDictionary<string, TelemetryDestinationObservation> Destinations,
    ImmutableArray<DroppedTelemetry> Dropped
) : TelemetryExporterObservation;

/// <summary>
///     Gives the work to one server at a time, when a check is due, and stores what it has seen. The work returns null when
///     the exporter does not answer; the stored states then stay.
/// </summary>
/// <returns>Whether the work ran.</returns>
public delegate Task<bool> RunTelemetryDeliveryCheck(
    Func<TelemetryDeliveryCheck, CancellationToken, Task<TelemetryExporterObservation?>> work,
    CancellationToken cancellationToken = default);
