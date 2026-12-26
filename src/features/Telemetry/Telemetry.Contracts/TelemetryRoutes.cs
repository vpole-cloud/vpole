// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;

namespace Pole.Features.Telemetry.Contracts;

/// <summary>A destination that gets data, with the resources that send it each signal.</summary>
public sealed record TelemetryRoute(
    string TenantId,
    TelemetryDestinationDescription Destination,
    ReadTelemetryDestinationCredentialsOutcome Credentials,
    ImmutableArray<string> LogResourceIds,
    ImmutableArray<string> MetricResourceIds,
    ImmutableArray<string> TraceResourceIds
);

/// <summary>
///     The current routes of all tenants, for the exporter that they share. Only the platform may use it: the result
///     contains credentials of every tenant.
/// </summary>
public delegate Task<IReadOnlyList<TelemetryRoute>> LoadTelemetryRoutes(CancellationToken cancellationToken = default);
