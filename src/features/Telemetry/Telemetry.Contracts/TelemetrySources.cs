// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Workloads;

namespace Pole.Features.Telemetry.Contracts;

/// <summary>
///     What a collector can gather from the pods of a resource type. Its names select containers of pods that carry
///     the resource's identity labels; other containers with these labels are internal parts and are not declared.
///     CPU and memory need no declaration, because the kubelet reports them for every container.
/// </summary>
public sealed record TelemetrySources(
    TelemetryLogSource Logs,
    TelemetryMetricsSource Metrics,
    bool ExportsOtlp
)
{
    /// <summary>
    ///     What a resource of this type can send. Every type has logs and at least the CPU and memory metrics; traces
    ///     need a workload that exports them.
    /// </summary>
    public DeliveredTelemetrySignals Signals => new(true, true, ExportsOtlp);

    /// <summary>The ports that every resource of the type opens for the collector.</summary>
    public ImmutableList<NetworkPort> MetricsPorts =>
        Metrics is FixedMetricsEndpoints(var endpoints)
            ? [.. endpoints.Select(endpoint => NetworkPort.Create(endpoint.Port)).Distinct()]
            : [];
}

/// <summary>Which containers write logs that belong to the resource.</summary>
public closed record TelemetryLogSource;

/// <summary>
///     Every container of the user, for a type whose container names differ per resource. The agent leaves out the
///     container that vPole adds.
/// </summary>
public sealed record EveryContainerLogs : TelemetryLogSource;

public sealed record NamedContainerLogs(
    ImmutableArray<string> Containers
) : TelemetryLogSource;

/// <summary>Where the resource serves Prometheus metrics.</summary>
public closed record TelemetryMetricsSource;

public sealed record NoMetricsEndpoints : TelemetryMetricsSource;

/// <summary>The same endpoints for every resource of the type.</summary>
public sealed record FixedMetricsEndpoints(
    ImmutableArray<TelemetryMetricsEndpoint> Endpoints
) : TelemetryMetricsSource;

/// <summary>
///     Each resource has its own setting. Its pods name the port, and an annotation of its Kubernetes Service carries the
///     path.
/// </summary>
public sealed record MetricsEndpointsPerResource : TelemetryMetricsSource;

/// <summary>Prometheus metrics over plain HTTP, on a named port of a named container.</summary>
public sealed record TelemetryMetricsEndpoint(
    string Container,
    string PortName,
    int Port,
    string Path
);
