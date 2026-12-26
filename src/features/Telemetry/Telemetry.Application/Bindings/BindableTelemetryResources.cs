// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Frozen;
using Pole.Features.Telemetry.Contracts;
using Pole.Workloads;

namespace Pole.Features.Telemetry.Application.Bindings;

/// <summary>
///     The resource types whose features registered them as <see cref="BindableTelemetryResource" />, and the providers
///     of those with endpoints per resource. An incomplete or repeated registration is rejected.
/// </summary>
public sealed class BindableTelemetryResources
{
    private readonly FrozenDictionary<string, ITelemetryMetricsEndpointProvider> providers;
    private readonly FrozenDictionary<string, BindableTelemetryResource> types;
    private readonly FrozenDictionary<string, ResourceTypeId> typesByKind;

    public BindableTelemetryResources(
        IEnumerable<BindableTelemetryResource> resources,
        IEnumerable<ITelemetryMetricsEndpointProvider> metricsProviders)
    {
        var registered = resources.ToArray();
        var endpoints = metricsProviders.ToArray();
        RejectRepeated(registered.Select(resource => resource.ResourceType.Value), "telemetry resource type");
        RejectRepeated(registered.Select(resource => resource.DeclarationKind), "telemetry declaration kind");
        RejectRepeated(endpoints.Select(provider => provider.ResourceType.Value), "metrics endpoint provider of type");

        var perResource = registered.Where(resource => resource.Sources.Metrics is MetricsEndpointsPerResource)
            .Select(resource => resource.ResourceType.Value)
            .ToHashSet(StringComparer.Ordinal);
        var provided = endpoints.Select(provider => provider.ResourceType.Value).ToHashSet(StringComparer.Ordinal);
        if (perResource.Except(provided).FirstOrDefault() is { } missing)
            throw new InvalidOperationException(
                $"Telemetry resource type '{missing}' has metrics endpoints per resource, but no provider reads them.");
        if (provided.Except(perResource).FirstOrDefault() is { } unused)
            throw new InvalidOperationException(
                $"A provider reads metrics endpoints of '{unused}', but that type does not declare them per resource.");

        types = registered.ToFrozenDictionary(resource => resource.ResourceType.Value, StringComparer.Ordinal);
        typesByKind = registered.ToFrozenDictionary(
            resource => resource.DeclarationKind,
            resource => resource.ResourceType,
            StringComparer.Ordinal);
        providers = endpoints.ToFrozenDictionary(provider => provider.ResourceType.Value, StringComparer.Ordinal);
    }

    public bool Contains(string resourceType) => types.ContainsKey(resourceType);

    /// <summary>The type that a manifest kind declares, or null when its telemetry cannot be bound.</summary>
    public ResourceTypeId? FindByKind(string? declarationKind) =>
        declarationKind is not null && typesByKind.TryGetValue(declarationKind, out var type) ? type : null;

    /// <summary>The sources of a type that <see cref="Contains" /> accepts.</summary>
    public TelemetrySources SourcesOf(ResourceTypeId resourceType) => types[resourceType.Value].Sources;

    /// <summary>The provider of a type with <see cref="MetricsEndpointsPerResource" />.</summary>
    public ITelemetryMetricsEndpointProvider MetricsProviderOf(ResourceTypeId resourceType) =>
        providers[resourceType.Value];

    private static void RejectRepeated(IEnumerable<string> values, string subject)
    {
        if (values.GroupBy(value => value, StringComparer.Ordinal).FirstOrDefault(group => group.Skip(1).Any()) is
            { } repeated)
            throw new InvalidOperationException($"The {subject} '{repeated.Key}' is registered more than once.");
    }
}
