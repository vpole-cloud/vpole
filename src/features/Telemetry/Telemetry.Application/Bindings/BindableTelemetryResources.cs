// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Frozen;
using Pole.Features.Telemetry.Contracts;

namespace Pole.Features.Telemetry.Application.Bindings;

/// <summary>The resource types whose features registered them as <see cref="BindableTelemetryResource" />.</summary>
public sealed class BindableTelemetryResources(
    IEnumerable<BindableTelemetryResource> resources
)
{
    private readonly FrozenSet<string> types = resources.Select(resource => resource.ResourceType.Value)
        .ToFrozenSet(StringComparer.Ordinal);

    public bool Contains(string resourceType) => types.Contains(resourceType);
}
