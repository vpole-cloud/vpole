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
}

/// <summary>Which containers write logs that belong to the resource.</summary>
public closed record TelemetryLogSource;

/// <summary>Every container, for a type whose container names differ per resource.</summary>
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

/// <summary>Each resource has its own setting, which an <see cref="ITelemetryMetricsEndpointProvider" /> reads.</summary>
public sealed record MetricsEndpointsPerResource : TelemetryMetricsSource;

/// <summary>
///     Prometheus metrics over plain HTTP. The container is null when its name differs per resource. Find the port in a
///     pod by <see cref="PortName" />: during a rollout, old pods can still have another number.
/// </summary>
public sealed record TelemetryMetricsEndpoint(
    string? Container,
    string PortName,
    int Port,
    string Path
);

/// <summary>
///     Reads the endpoints of a type that declares <see cref="MetricsEndpointsPerResource" />. The feature that owns the
///     type registers it as a singleton.
/// </summary>
public interface ITelemetryMetricsEndpointProvider
{
    ResourceTypeId ResourceType { get; }

    /// <summary>
    ///     The desired endpoints by resource ID, limited to the tenant. A resource without metrics has none; an unknown
    ///     resource is absent.
    /// </summary>
    Task<IReadOnlyDictionary<string, ImmutableArray<TelemetryMetricsEndpoint>>> LoadAsync(
        string tenantId,
        IReadOnlyCollection<string> resourceIds,
        CancellationToken cancellationToken = default);
}

public sealed record LoadTelemetryMetricsEndpointsRequest(
    string TenantId,
    IReadOnlyCollection<TelemetryResourceIdentity> Resources
);

public sealed record ResourceMetricsEndpoints(
    TelemetryResourceIdentity Resource,
    ImmutableArray<TelemetryMetricsEndpoint> Endpoints
);

/// <summary>
///     The current endpoints of each resource that is registered in the tenant and has a bindable type; others are
///     absent. A resource that is being deleted keeps its endpoints until it is unregistered. It does no authorization.
/// </summary>
public delegate Task<IReadOnlyList<ResourceMetricsEndpoints>> LoadTelemetryMetricsEndpoints(
    LoadTelemetryMetricsEndpointsRequest request,
    CancellationToken cancellationToken = default);
