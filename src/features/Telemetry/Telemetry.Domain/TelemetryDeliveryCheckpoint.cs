// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson.Serialization.Attributes;

namespace Pole.Features.Telemetry.Domain;

/// <summary>The time of the last log line that was read from a pod.</summary>
public sealed record TelemetryLogPosition(
    string PodUid,
    DateTime AtUtc
);

/// <summary>When the exporter was last looked at, and which server does it now. There is one document.</summary>
/// <param name="Id">Always <see cref="OnlyId" />.</param>
/// <param name="Revision">Advances with every write, so that only one server can claim a check.</param>
/// <param name="DueAtUtc">When the next check may start.</param>
/// <param name="LeaseExpiresAtUtc">Until then the check belongs to the server that has claimed it.</param>
/// <param name="CheckedAtUtc">The last check that has read the exporter or found that it is stopped.</param>
/// <param name="StoppedSinceUtc">
///     Since when there is no exporter. It then counts for every destination, and their own states wait. Null while it runs.
/// </param>
/// <param name="Positions">What was already read. A line that is read again would count twice.</param>
/// <param name="OtherHeader">
///     Data with a header that does not belong to its pod. It can come from a pod that is gone, so it names nobody.
/// </param>
public sealed record TelemetryDeliveryCheckpoint(
    [property: BsonId] string Id,
    long Revision,
    DateTime DueAtUtc,
    DateTime LeaseExpiresAtUtc,
    DateTime? CheckedAtUtc,
    DateTime? StoppedSinceUtc,
    ImmutableArray<TelemetryLogPosition> Positions,
    DroppedSignals OtherHeader
)
{
    public const string OnlyId = "deliveries";

    private static readonly TimeSpan BetweenChecks = TimeSpan.FromSeconds(30);

    /// <summary>Longer than a check may take.</summary>
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(3);

    public static TelemetryDeliveryCheckpoint Initial { get; } = new(
        OnlyId,
        0,
        DateTime.UnixEpoch,
        DateTime.UnixEpoch,
        null,
        null,
        [],
        DroppedSignals.None);

    public bool IsDue(DateTime nowUtc) => DueAtUtc <= nowUtc && LeaseExpiresAtUtc <= nowUtc;

    public TelemetryDeliveryCheckpoint Claim(DateTime nowUtc) => this with
    {
        Revision = checked(Revision + 1), DueAtUtc = nowUtc + BetweenChecks, LeaseExpiresAtUtc = nowUtc + Lease,
    };

    /// <summary>Without an answer of the exporter. The stored states keep the time of the last answer.</summary>
    public TelemetryDeliveryCheckpoint Release() => this with
    {
        Revision = checked(Revision + 1), LeaseExpiresAtUtc = DateTime.UnixEpoch,
    };

    public TelemetryDeliveryCheckpoint Complete(
        ImmutableArray<TelemetryLogPosition> positions,
        DroppedSignals otherHeader,
        DateTime nowUtc) => Release() with
    {
        CheckedAtUtc = nowUtc, StoppedSinceUtc = null, Positions = positions, OtherHeader = otherHeader,
    };

    public TelemetryDeliveryCheckpoint Stop(DateTime nowUtc) => Release() with
    {
        CheckedAtUtc = nowUtc, StoppedSinceUtc = StoppedSinceUtc ?? nowUtc,
    };

    /// <summary>The exporter runs again, but nothing new is known about the destinations.</summary>
    public TelemetryDeliveryCheckpoint Resume() => Release() with { StoppedSinceUtc = null };
}
