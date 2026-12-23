// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Frozen;
using Pole.Features.Telemetry.Contracts;
using Pole.Workloads;

namespace Pole.Features.Telemetry.Application.Bindings;

/// <summary>The resource types whose features registered them as <see cref="BindableTelemetryResource" />.</summary>
public sealed class BindableTelemetryResources(
    IEnumerable<BindableTelemetryResource> resources
)
{
    private readonly FrozenSet<string> types = resources.Select(resource => resource.ResourceType.Value)
        .ToFrozenSet(StringComparer.Ordinal);

    private readonly FrozenDictionary<string, ResourceTypeId> typesByKind = resources.ToFrozenDictionary(
        resource => resource.DeclarationKind,
        resource => resource.ResourceType,
        StringComparer.Ordinal);

    public bool Contains(string resourceType) => types.Contains(resourceType);

    /// <summary>The type that a manifest kind declares, or null when its telemetry cannot be bound.</summary>
    public ResourceTypeId? FindByKind(string? declarationKind) =>
        declarationKind is not null && typesByKind.TryGetValue(declarationKind, out var type) ? type : null;
}
