// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Driver;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Kubernetes;
using Pole.Features.WebServices.Application.Mongo;
using Pole.Features.WebServices.Domain;
using Pole.Workloads;

namespace Pole.Features.WebServices.Application.Telemetry;

public static class WebServiceTelemetry
{
    /// <summary>The container is named after the service, so it has no fixed name.</summary>
    public static BindableTelemetryResource Resource { get; } = new(
        WebServiceResourceDeployment.ResourceType,
        "WebService",
        new TelemetrySources(new EveryContainerLogs(), new MetricsEndpointsPerResource(), ExportsOtlp: true));
}

/// <summary>Reads the metrics setting, so a new path needs no change of the pods.</summary>
internal sealed class WebServiceMetricsEndpoints(
    IMongoCollection<WebService> services
) : ITelemetryMetricsEndpointProvider
{
    public ResourceTypeId ResourceType => WebServiceResourceDeployment.ResourceType;

    public async Task<IReadOnlyDictionary<string, ImmutableArray<TelemetryMetricsEndpoint>>> LoadAsync(
        string tenantId,
        IReadOnlyCollection<string> resourceIds,
        CancellationToken cancellationToken = default)
    {
        var found = await services.Find(WebServiceFilters.ByIds(tenantId, resourceIds)).ToListAsync(cancellationToken);
        return found.ToDictionary(service => service.Id, Endpoints, StringComparer.Ordinal);
    }

    private static ImmutableArray<TelemetryMetricsEndpoint> Endpoints(WebService service) =>
        service.Spec.Metrics is { } metrics
            ? [new TelemetryMetricsEndpoint(null, WebServiceInKubernetes.MetricsPortName, metrics.Port, metrics.Path)]
            : [];
}
