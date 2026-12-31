// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;

namespace Pole.Features.Telemetry.Contracts;

/// <summary>
///     A destination that gets data, with the resources that have chosen it for each signal, and the groups whose default it
///     is. Resources that follow their group are not listed, so a new one changes nothing.
/// </summary>
/// <param name="FollowedGroupIds">Those of the groups in which at least one resource follows the default.</param>
public sealed record TelemetryRoute(
    string TenantId,
    TelemetryDestinationDescription Destination,
    ReadTelemetryDestinationCredentialsOutcome Credentials,
    ImmutableArray<string> LogResourceIds,
    ImmutableArray<string> MetricResourceIds,
    ImmutableArray<string> TraceResourceIds,
    ImmutableArray<string> LogGroupIds,
    ImmutableArray<string> MetricGroupIds,
    ImmutableArray<string> TraceGroupIds,
    ImmutableArray<string> FollowedGroupIds
);

/// <param name="Destinations">Every destination that a resource or a group uses.</param>
/// <param name="OwnChoiceResourceIds">
///     Resources that do not follow the default of their group: they have their own destination or send nothing. The default
///     must not get their data, also when their own destination cannot be used.
/// </param>
public sealed record TelemetryRoutes(
    IReadOnlyList<TelemetryRoute> Destinations,
    IReadOnlyList<string> OwnChoiceResourceIds
);

/// <summary>
///     The current routes of all tenants, for the exporter that they share. Only the platform may use it: the result
///     contains credentials of every tenant.
/// </summary>
public delegate Task<TelemetryRoutes> LoadTelemetryRoutes(CancellationToken cancellationToken = default);
