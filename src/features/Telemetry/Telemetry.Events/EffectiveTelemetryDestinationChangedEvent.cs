// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;
using MassTransit;
using Pole.Features.Events.Abstractions;

namespace Pole.Features.Telemetry.Events;

/// <summary>
///     The destination of one resource, or of every resource in a group without its own binding, may have changed. It
///     names what to read again and not the new value, so duplicates and reordering are harmless.
/// </summary>
[EntityName("pole.telemetry/v1/effective-destination-changed")]
public sealed record EffectiveTelemetryDestinationChangedEvent(
    string ResourceGroupId,
    EffectiveTelemetryScope Scope,
    EventCore EventCore
) : IPoleEvent;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(ResourceTelemetryScope), "resource")]
[JsonDerivedType(typeof(ResourceGroupTelemetryScope), "resource-group")]
public abstract record EffectiveTelemetryScope;

public sealed record ResourceTelemetryScope(
    string ResourceType,
    string ResourceId
) : EffectiveTelemetryScope;

/// <summary>The group default was set, changed or removed.</summary>
public sealed record ResourceGroupTelemetryScope : EffectiveTelemetryScope;
