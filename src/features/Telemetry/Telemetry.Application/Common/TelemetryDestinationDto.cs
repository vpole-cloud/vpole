// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.GitOps.Contracts;
using Pole.Features.Telemetry.Domain;

namespace Pole.Features.Telemetry.Application.Common;

/// <summary><see cref="GitOps" /> is set when a GitOps source manages the destination.</summary>
public sealed record TelemetryDestinationDto(
    string Id,
    string Name,
    string ResourceGroupId,
    string IsolationScopeId,
    TelemetryDestinationSettingsDto Settings,
    long Revision,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    GitResourceStatus? GitOps = null
)
{
    public static TelemetryDestinationDto From(TelemetryDestination destination, GitResourceStatus? gitOps = null) =>
        new(
            destination.Id,
            destination.Name,
            destination.ResourceGroupId,
            destination.IsolationScopeId,
            destination.Settings.ToDto(),
            destination.Revision,
            destination.Timestamps.CreatedAtUtc,
            destination.Timestamps.UpdatedAtUtc,
            gitOps);
}
