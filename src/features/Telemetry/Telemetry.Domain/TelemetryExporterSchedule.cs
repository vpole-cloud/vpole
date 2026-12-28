// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson.Serialization.Attributes;

namespace Pole.Features.Telemetry.Domain;

/// <summary>
///     When the exporter gets its next configuration. Every new configuration restarts the exporter that all tenants
///     share, so changes are collected first. Urgent ones skip that.
/// </summary>
/// <param name="Id">There is only one schedule.</param>
/// <param name="Revision">Changes with every write.</param>
/// <param name="Changes">What has not reached the exporter yet, or null.</param>
/// <param name="LastRolloutAtUtc">When the exporter got its current configuration.</param>
/// <param name="Settled">No pod was being replaced when the last turn ended.</param>
/// <param name="FullPassAtUtc">When the exporter is compared even without a known change.</param>
/// <param name="ObserveAtUtc">When to look at the pods again.</param>
/// <param name="RetryAtUtc">Nothing happens before this time, because the last turn failed.</param>
/// <param name="LeaseExpiresAtUtc">Until then the turn belongs to one server.</param>
public sealed record TelemetryExporterSchedule(
    [property: BsonId] string Id,
    long Revision,
    PendingTelemetryChanges? Changes,
    DateTime LastRolloutAtUtc,
    bool Settled,
    DateTime FullPassAtUtc,
    DateTime ObserveAtUtc,
    DateTime RetryAtUtc,
    DateTime LeaseExpiresAtUtc
)
{
    public const string OnlyId = "exporter";

    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan QuietTime = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan BetweenRollouts = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan BetweenUrgentRollouts = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LongestRollout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan BetweenFullPasses = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan BetweenObservations = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AfterFailure = TimeSpan.FromSeconds(15);

    /// <summary>Due at once: after an installation nobody has recorded a change.</summary>
    public static TelemetryExporterSchedule Initial { get; } = new(
        OnlyId,
        0,
        null,
        DateTime.UnixEpoch,
        true,
        DateTime.UnixEpoch,
        DateTime.UnixEpoch,
        DateTime.UnixEpoch,
        DateTime.UnixEpoch);

    public TelemetryExporterTurn DueAt(DateTime nowUtc)
    {
        if (LeaseExpiresAtUtc > nowUtc || RetryAtUtc > nowUtc)
            return TelemetryExporterTurn.None;
        if (MayRollOut(nowUtc) && (Changes?.Urgent == true || FullPassAtUtc <= nowUtc || ChangesAreCollected(nowUtc)))
            return TelemetryExporterTurn.Full;
        return ObserveAtUtc <= nowUtc ? TelemetryExporterTurn.Observe : TelemetryExporterTurn.None;
    }

    public TelemetryExporterSchedule Change(bool urgent, DateTime nowUtc) => Next() with
    {
        Changes = new PendingTelemetryChanges(
            checked((Changes?.Count ?? 0) + 1),
            Changes?.FirstAtUtc ?? nowUtc,
            nowUtc,
            urgent || Changes?.Urgent == true),
    };

    public TelemetryExporterSchedule Claim(DateTime nowUtc) => Next() with { LeaseExpiresAtUtc = nowUtc + Lease };

    public TelemetryExporterSchedule Fail(DateTime nowUtc) => Next() with
    {
        RetryAtUtc = nowUtc + AfterFailure,
        LeaseExpiresAtUtc = DateTime.UnixEpoch,
    };

    /// <param name="rolledOut">The exporter got a new configuration. This turn does it only to replace a broken one.</param>
    /// <param name="settled">No pod is being replaced.</param>
    /// <param name="nowUtc">The end of the turn.</param>
    public TelemetryExporterSchedule CompleteObservation(
        bool rolledOut,
        bool settled,
        DateTime nowUtc) => Next() with
    {
        LastRolloutAtUtc = rolledOut ? nowUtc : LastRolloutAtUtc,
        Settled = settled,
        ObserveAtUtc = nowUtc + (settled ? BetweenFullPasses : BetweenObservations),
        LeaseExpiresAtUtc = DateTime.UnixEpoch,
    };

    /// <param name="handled">The changes that were known when the turn began. Later ones still wait.</param>
    /// <param name="rolledOut">The exporter got a new configuration.</param>
    /// <param name="settled">No pod is being replaced.</param>
    /// <param name="nowUtc">The end of the turn.</param>
    public TelemetryExporterSchedule CompleteFull(
        PendingTelemetryChanges? handled,
        bool rolledOut,
        bool settled,
        DateTime nowUtc) => CompleteObservation(rolledOut, settled, nowUtc) with
    {
        Changes = Changes == handled ? null : Changes! with { FirstAtUtc = Changes.LastAtUtc },
        FullPassAtUtc = nowUtc + BetweenFullPasses,
    };

    /// <summary>
    ///     Every revision gets the time to replace all pods. Otherwise a tenant that changes something again and again could
    ///     keep the exporter of everybody from ever becoming ready.
    /// </summary>
    private bool MayRollOut(DateTime nowUtc) =>
        LastRolloutAtUtc + (Changes?.Urgent == true ? BetweenUrgentRollouts : BetweenRollouts) <= nowUtc &&
        (Settled || LastRolloutAtUtc + LongestRollout <= nowUtc);

    private bool ChangesAreCollected(DateTime nowUtc) => Changes is { } changes &&
        (changes.LastAtUtc + QuietTime <= nowUtc || changes.FirstAtUtc + LongestWait <= nowUtc);

    private TelemetryExporterSchedule Next() => this with { Revision = checked(Revision + 1) };
}

public sealed record PendingTelemetryChanges(
    long Count,
    DateTime FirstAtUtc,
    DateTime LastAtUtc,
    bool Urgent
);

public enum TelemetryExporterTurn
{
    None,

    /// <summary>Look at the pods and repair what is missing. A new configuration still waits.</summary>
    Observe,

    /// <summary>Compare the exporter with the current routes and replace its configuration when it differs.</summary>
    Full,
}
