// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Telemetry.Application.Mongo;
using Pole.Features.Telemetry.Domain;

namespace Pole.Features.Telemetry.Application.Destinations;

/// <summary>
///     Bindings and group defaults that send telemetry to a destination. A writer that starts to use a destination
///     takes its fence, and deletion checks for users, so in concurrent transactions one of the two is retried and
///     then sees the other.
/// </summary>
public sealed class TelemetryDestinationReferences(
    IMongoCollection<TelemetryDestination> destinations,
    IMongoCollection<TelemetryBinding> bindings,
    IMongoCollection<TelemetryGroupDefault> groupDefaults
)
{
    /// <summary>The destination after its fence was advanced, or null when it does not exist.</summary>
    public async Task<TelemetryDestination?> FenceAsync(
        string tenantId,
        string destinationId,
        IClientSessionHandle session,
        CancellationToken ct) => await destinations.FindOneAndUpdateAsync(
        session,
        TelemetryDestinationFilters.ById(tenantId, destinationId),
        Builders<TelemetryDestination>.Update.Inc(destination => destination.ReferenceFence, 1),
        new FindOneAndUpdateOptions<TelemetryDestination> { ReturnDocument = ReturnDocument.After },
        ct);

    public async Task<bool> AnyAsync(
        string tenantId,
        string destinationId,
        IClientSessionHandle session,
        CancellationToken ct) =>
        await bindings.Find(session, TelemetryBindingFilters.ToDestination(tenantId, destinationId)).AnyAsync(ct) ||
        await groupDefaults.Find(session, TelemetryGroupDefaultFilters.ToDestination(tenantId, destinationId))
            .AnyAsync(ct);
}
