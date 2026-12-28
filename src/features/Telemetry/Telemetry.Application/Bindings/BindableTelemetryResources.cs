// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Frozen;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.Telemetry.Domain;
using Pole.Workloads;

namespace Pole.Features.Telemetry.Application.Bindings;

/// <summary>
///     The resource types whose features registered them as <see cref="BindableTelemetryResource" />. A repeated
///     registration is rejected.
/// </summary>
public sealed class BindableTelemetryResources
{
    private readonly FrozenDictionary<string, TelemetrySignals> signalsByType;
    private readonly FrozenDictionary<string, ResourceTypeId> typesByKind;

    public BindableTelemetryResources(IEnumerable<BindableTelemetryResource> resources)
    {
        var registered = resources.ToArray();
        RejectRepeated(registered.Select(resource => resource.ResourceType.Value), "telemetry resource type");
        RejectRepeated(registered.Select(resource => resource.DeclarationKind), "telemetry declaration kind");

        signalsByType = registered.ToFrozenDictionary(
            resource => resource.ResourceType.Value,
            resource => new TelemetrySignals(
                resource.Sources.Signals.Logs,
                resource.Sources.Signals.Metrics,
                resource.Sources.Signals.Traces),
            StringComparer.Ordinal);
        typesByKind = registered.ToFrozenDictionary(
            resource => resource.DeclarationKind,
            resource => resource.ResourceType,
            StringComparer.Ordinal);
    }

    public bool Contains(string resourceType) => signalsByType.ContainsKey(resourceType);

    /// <summary>What a resource of the type can send. Nothing when its telemetry cannot be bound.</summary>
    public TelemetrySignals SignalsOf(string resourceType) => signalsByType.GetValueOrDefault(resourceType) ??
        new TelemetrySignals(false, false, false);

    /// <summary>The type that a manifest kind declares, or null when its telemetry cannot be bound.</summary>
    public ResourceTypeId? FindByKind(string? declarationKind) =>
        declarationKind is not null && typesByKind.TryGetValue(declarationKind, out var type) ? type : null;

    private static void RejectRepeated(IEnumerable<string> values, string subject)
    {
        if (values.GroupBy(value => value, StringComparer.Ordinal).FirstOrDefault(group => group.Skip(1).Any()) is
            { } repeated)
            throw new InvalidOperationException($"The {subject} '{repeated.Key}' is registered more than once.");
    }
}
