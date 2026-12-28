// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using Pole.Multitenancy.Primitives;

namespace Pole.Features.Telemetry.Domain;

public enum TelemetryDeliveryStatus
{
    /// <summary>Nothing was delivered or refused yet.</summary>
    NoData,
    Delivering,
    Failing,
}

public enum TelemetryDeliveryReason
{
    CredentialsRejected,
    NoAnswer,
    CertificateNotTrusted,
    AddressNotAllowed,
    SecretNotReadable,
    RateLimited,
    DestinationError,
    RequestRefused,
    SettingsUnusable,
    CollectorUnavailable,
    Unknown,
}

/// <summary>What one check has seen of one signal.</summary>
/// <param name="Delivered">Whether the destination took data.</param>
/// <param name="Lost">Whether data is gone.</param>
/// <param name="Retried">Whether a request failed that will be repeated.</param>
/// <param name="Reason">The last known reason of a loss or a retry.</param>
public sealed record SignalDeliveryObservation(
    bool Delivered,
    bool Lost,
    bool Retried,
    TelemetryDeliveryReason? Reason
);

/// <summary>Requests that fail and are repeated, since the last delivery.</summary>
public sealed record TelemetryRetries(
    DateTime SinceUtc,
    DateTime LastAtUtc,
    [property: BsonRepresentation(BsonType.String)]
    TelemetryDeliveryReason? Reason
);

/// <summary>
///     The state of one signal of a destination. It changes only with evidence: without data the last state stays, so a
///     failure lasts until the next delivery.
/// </summary>
public sealed record SignalDelivery(
    [property: BsonRepresentation(BsonType.String)]
    TelemetryDeliveryStatus Status,
    [property: BsonRepresentation(BsonType.String)]
    TelemetryDeliveryReason? Reason,
    DateTime? SinceUtc,
    DateTime? LastAcceptedAtUtc,
    TelemetryRetries? Retries
)
{
    // The exporter waits up to 45 seconds between two attempts, and one attempt can take 10. A short error is no failure.
    private static readonly TimeSpan LongestRetries = TimeSpan.FromSeconds(90);

    // Later, a delivery between them was not seen, for example because the pod stopped before it wrote the count.
    private static readonly TimeSpan LongestSilence = TimeSpan.FromMinutes(3);

    public static SignalDelivery NoData { get; } = new(TelemetryDeliveryStatus.NoData, null, null, null, null);

    public SignalDelivery Observe(SignalDeliveryObservation seen, DateTime nowUtc)
    {
        var current = seen.Delivered ? this with { LastAcceptedAtUtc = nowUtc } : this;
        // A loss counts more than a delivery at the same time, for example when the destination limits the rate.
        if (seen.Lost)
            return current.Fail(seen.Reason ?? Retries?.Reason ?? Reason, nowUtc) with { Retries = null };
        if (seen.Delivered)
            return current with
            {
                Status = TelemetryDeliveryStatus.Delivering,
                Reason = null,
                SinceUtc = Status == TelemetryDeliveryStatus.Delivering ? SinceUtc : nowUtc,
                Retries = null,
            };
        if (!seen.Retried)
            return this;
        var earlier = Retries?.LastAtUtc + LongestSilence >= nowUtc ? Retries : null;
        var retries = new TelemetryRetries(earlier?.SinceUtc ?? nowUtc, nowUtc, seen.Reason ?? earlier?.Reason);
        return (Status == TelemetryDeliveryStatus.Failing || nowUtc - retries.SinceUtc >= LongestRetries
                ? Fail(retries.Reason ?? Reason, retries.SinceUtc)
                : this) with
            {
                Retries = retries
            };
    }

    /// <summary>Another reason does not begin a new failure.</summary>
    public SignalDelivery Fail(TelemetryDeliveryReason? reason, DateTime sinceUtc) => this with
    {
        Status = TelemetryDeliveryStatus.Failing,
        Reason = reason ?? TelemetryDeliveryReason.Unknown,
        SinceUtc = Status == TelemetryDeliveryStatus.Failing ? SinceUtc : sinceUtc,
    };
}

/// <summary>What the last checks have seen of a destination.</summary>
/// <param name="Id">The ID of the destination.</param>
/// <param name="TenantId">The tenant of the destination.</param>
/// <param name="Settings">
///     The version of the endpoint and credentials that the states belong to. Null while the exporter does not run the destination.
/// </param>
/// <param name="Logs">Null when nobody sends logs.</param>
/// <param name="Metrics">Null when nobody sends metrics.</param>
/// <param name="Traces">Null when nobody sends traces.</param>
public sealed record TelemetryDestinationDelivery(
    [property: BsonId, BsonRepresentation(BsonType.ObjectId)]
    string Id,
    [property: BsonRepresentation(BsonType.ObjectId)]
    string TenantId,
    long? Settings,
    SignalDelivery? Logs,
    SignalDelivery? Metrics,
    SignalDelivery? Traces
) : ITenantOwned
{
    public static TelemetryDestinationDelivery Create(string id, string tenantId) =>
        new(id, tenantId, null, null, null, null);

    /// <summary>Other settings begin without a state, so an error does not outlive its repair.</summary>
    public TelemetryDestinationDelivery Observe(
        long settings,
        SignalDeliveryObservation? logs,
        SignalDeliveryObservation? metrics,
        SignalDeliveryObservation? traces,
        DateTime nowUtc)
    {
        var known = settings == Settings;
        return this with
        {
            Settings = settings,
            Logs = Next(Logs, logs),
            Metrics = Next(Metrics, metrics),
            Traces = Next(Traces, traces),
        };

        SignalDelivery? Next(SignalDelivery? current, SignalDeliveryObservation? seen) => seen is null
            ? null
            : ((known ? current : null) ?? SignalDelivery.NoData).Observe(seen, nowUtc);
    }

    /// <summary>The exporter does not run the destination, so data of every signal is dropped.</summary>
    public TelemetryDestinationDelivery Stop(TelemetryDeliveryReason reason, DateTime nowUtc) => this with
    {
        Settings = null,
        Logs = (Logs ?? SignalDelivery.NoData).Fail(reason, nowUtc) with { Retries = null },
        Metrics = (Metrics ?? SignalDelivery.NoData).Fail(reason, nowUtc) with { Retries = null },
        Traces = (Traces ?? SignalDelivery.NoData).Fail(reason, nowUtc) with { Retries = null },
    };
}
