// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Telemetry.Application.Mongo;
using Pole.Features.Telemetry.Domain;

namespace Pole.Features.Telemetry.Application.Destinations;

/// <summary>
///     Finds the group of a telemetry destination the caller can see, for the Mediator's resource-group check. It is
///     also registered under <see cref="TelemetryResourceTypes.Destination" />, so other operations can target it.
/// </summary>
internal sealed class TelemetryDestinationGroupLocator(
    IMongoCollection<TelemetryDestination> destinations
) : IResourceGroupLocator<TelemetryDestination>
{
    public static ResourceNotFoundProblem NotFound { get; } = new(
        "telemetry.destination-not-found",
        "Telemetry destination not found",
        "destinationId");

    public static NamedResourceType Named { get; } = new(
        TelemetryResourceTypes.Destination.Value,
        TelemetryPermissions.DestinationsRead,
        TelemetryPermissions.DestinationsWrite,
        TelemetryDeclarationKinds.Destination);

    public Task<string?> LocateAsync(
        TenantReadScope scope,
        string resourceId,
        CancellationToken cancellationToken) => destinations
        .Find(TelemetryDestinationFilters.VisibleById(scope, resourceId))
        .Project(destination => (string?)destination.ResourceGroupId)
        .FirstOrDefaultAsync(cancellationToken);
}
