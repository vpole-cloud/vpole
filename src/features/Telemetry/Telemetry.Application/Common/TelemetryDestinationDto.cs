// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Telemetry.Domain;

namespace Pole.Features.Telemetry.Application.Common;

public sealed record TelemetryDestinationDto(
    string Id,
    string Name,
    string ResourceGroupId,
    string IsolationScopeId,
    TelemetryDestinationSettingsDto Settings,
    long Revision,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc
)
{
    public static TelemetryDestinationDto From(TelemetryDestination destination) => new(
        destination.Id,
        destination.Name,
        destination.ResourceGroupId,
        destination.IsolationScopeId,
        destination.Settings.ToDto(),
        destination.Revision,
        destination.Timestamps.CreatedAtUtc,
        destination.Timestamps.UpdatedAtUtc);
}
