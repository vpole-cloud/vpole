// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using Pole.Multitenancy.Primitives;

namespace Pole.Features.Telemetry.Domain;

/// <summary>Data of one signal that the receiver dropped. Forgotten an hour after the last time.</summary>
public sealed record DroppedSignal(
    long Count,
    DateTime SinceUtc,
    DateTime LastAtUtc
)
{
    private static readonly TimeSpan Remembered = TimeSpan.FromHours(1);

    public static DroppedSignal Add(
        DroppedSignal? current,
        long count,
        DateTime atUtc) => current is null
        ? new DroppedSignal(count, atUtc, atUtc)
        : current with
        {
            Count = checked(current.Count + count),
            LastAtUtc = atUtc > current.LastAtUtc ? atUtc : current.LastAtUtc,
        };

    public bool IsCurrent(DateTime nowUtc) => LastAtUtc + Remembered > nowUtc;
}

public sealed record DroppedSignals(
    DroppedSignal? Logs,
    DroppedSignal? Metrics,
    DroppedSignal? Traces
)
{
    public static DroppedSignals None { get; } = new(null, null, null);

    [BsonIgnore] public bool HasAny => Logs is not null || Metrics is not null || Traces is not null;

    public DroppedSignals At(DateTime nowUtc) => new(
        Current(Logs, nowUtc),
        Current(Metrics, nowUtc),
        Current(Traces, nowUtc));

    private static DroppedSignal? Current(DroppedSignal? signal, DateTime nowUtc) =>
        signal?.IsCurrent(nowUtc) == true ? signal : null;
}

/// <summary>A web service or function that sends OTLP without the header of vPole.</summary>
public sealed record TelemetrySenderWithoutHeader(
    [property: BsonId, BsonRepresentation(BsonType.ObjectId)]
    string Id,
    [property: BsonRepresentation(BsonType.ObjectId)]
    string TenantId,
    DroppedSignals Dropped
) : ITenantOwned;
