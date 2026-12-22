// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;
using MassTransit;
using Pole.Features.Events.Abstractions;

namespace Pole.Features.Telemetry.Events;

/// <summary>
///     A telemetry destination was created, changed or deleted, or its credentials may have changed. It says what to
///     read again and carries no settings, so duplicate and reordered deliveries are harmless.
/// </summary>
[EntityName("pole.telemetry/v1/telemetry-destination-changed")]
public sealed record TelemetryDestinationChangedEvent(
    string DestinationId,
    string ResourceGroupId,
    long Revision,
    TelemetryDestinationChange Change,
    EventCore EventCore
) : IPoleEvent;

[JsonConverter(typeof(JsonStringEnumConverter<TelemetryDestinationChange>))]
public enum TelemetryDestinationChange
{
    Created,
    SettingsChanged,

    /// <summary>
    ///     A Secret that the settings reference has new values, or grants on it were added or removed. The credentials may
    ///     be different, withdrawn or readable again; the revision is unchanged.
    /// </summary>
    CredentialsChanged,

    Deleted,
}
