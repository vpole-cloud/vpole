// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Telemetry.Application.Bindings;
using Pole.Features.Telemetry.Contracts;

namespace Pole.Features.Telemetry.Application.Sources;

public sealed class TelemetryMetricsEndpointReads(
    LoadRegisteredResources loadResources,
    BindableTelemetryResources bindable
)
{
    /// <summary>The <see cref="LoadTelemetryMetricsEndpoints" /> contract.</summary>
    public async Task<IReadOnlyList<ResourceMetricsEndpoints>> LoadAsync(
        LoadTelemetryMetricsEndpointsRequest request,
        CancellationToken ct)
    {
        RegisteredResourceIdentity[] requested =
        [
            .. request.Resources
                .Where(resource => bindable.Contains(resource.ResourceType.Value))
                .Distinct()
                .Select(resource => new RegisteredResourceIdentity(resource.ResourceType, resource.ResourceId)),
        ];
        if (requested.Length == 0)
            return [];

        var result = new List<ResourceMetricsEndpoints>();
        var registered = await loadResources(new LoadRegisteredResourcesRequest(request.TenantId, requested), ct);
        foreach (var type in registered.GroupBy(resource => resource.ResourceTypeId, resource => resource.ResourceId))
        {
            string[] ids = [.. type];
            var endpoints = bindable.SourcesOf(type.Key).Metrics switch
            {
                NoMetricsEndpoints => Same(ids, []),
                FixedMetricsEndpoints(var shared) => Same(ids, shared),
                MetricsEndpointsPerResource => await bindable.MetricsProviderOf(type.Key)
                    .LoadAsync(request.TenantId, ids, ct),
            };
            result.AddRange(
                ids.Where(endpoints.ContainsKey)
                    .Select(id => new ResourceMetricsEndpoints(
                        new TelemetryResourceIdentity(type.Key, id),
                        endpoints[id])));
        }

        return result;
    }

    private static IReadOnlyDictionary<string, ImmutableArray<TelemetryMetricsEndpoint>> Same(
        IEnumerable<string> ids,
        ImmutableArray<TelemetryMetricsEndpoint> endpoints) =>
        ids.ToDictionary(id => id, _ => endpoints, StringComparer.Ordinal);
}
