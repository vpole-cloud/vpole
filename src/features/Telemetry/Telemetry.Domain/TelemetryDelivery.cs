// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace Pole.Features.Telemetry.Domain;

/// <summary>Which signals a destination receives.</summary>
public sealed record TelemetrySignals(
    bool Logs,
    bool Metrics,
    bool Traces
)
{
    [BsonIgnore] public bool HasAny => Logs || Metrics || Traces;

    /// <summary>The signals that are in both.</summary>
    public TelemetrySignals And(TelemetrySignals other) => new(
        Logs && other.Logs,
        Metrics && other.Metrics,
        Traces && other.Traces);
}

/// <summary>What a resource says about its own telemetry. Without it, the resource follows its group's default.</summary>
[BsonDiscriminator(RootClass = true)]
[BsonKnownTypes(typeof(DestinationDelivery), typeof(OptedOutDelivery))]
public closed record TelemetryDelivery;

public sealed record DestinationDelivery(
    [property: BsonRepresentation(BsonType.ObjectId)]
    string DestinationId,
    TelemetrySignals Signals
) : TelemetryDelivery
{
    public static DestinationDelivery Create(string destinationId, TelemetrySignals signals) => signals.HasAny
        ? new DestinationDelivery(ObjectId.Parse(destinationId).ToString(), signals)
        : throw new ArgumentException("Select at least one signal.", nameof(signals));
}

/// <summary>The resource sends nothing, also when its group has a default.</summary>
public sealed record OptedOutDelivery : TelemetryDelivery;

/// <summary>Where the telemetry of a resource goes after its own binding and the group's default are combined.</summary>
public closed record EffectiveTelemetry
{
    public static EffectiveTelemetry Resolve(TelemetryDelivery? own, DestinationDelivery? groupDefault) => own switch
    {
        DestinationDelivery delivery => new EffectiveDelivery(delivery, false),
        OptedOutDelivery => new EffectiveOptOut(),
        null => groupDefault is null ? new EffectiveNotConfigured() : new EffectiveDelivery(groupDefault, true),
    };
}

public sealed record EffectiveDelivery(
    DestinationDelivery Delivery,
    bool FromGroupDefault
) : EffectiveTelemetry;

public sealed record EffectiveOptOut : EffectiveTelemetry;

public sealed record EffectiveNotConfigured : EffectiveTelemetry;
