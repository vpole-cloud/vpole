// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Telemetry.Application.Mongo;
using Pole.Features.Telemetry.Domain;

namespace Pole.Features.Telemetry.Application.Destinations;

public sealed record TelemetryDestinationPage(
    IReadOnlyList<TelemetryDestination> Items,
    long TotalCount
);

public sealed class TelemetryDestinationReads(
    IMongoCollection<TelemetryDestination> destinations
)
{
    public async Task<TelemetryDestination?> LoadAsync(
        string tenantId,
        string id,
        CancellationToken ct) =>
        await destinations.Find(TelemetryDestinationFilters.ById(tenantId, id)).FirstOrDefaultAsync(ct);

    public Task<bool> AnyUsesSecretAsync(
        string tenantId,
        string resourceGroupId,
        string secretId,
        CancellationToken ct) => destinations
        .Find(TelemetryDestinationFilters.UsingSecret(tenantId, resourceGroupId, secretId))
        .AnyAsync(ct);

    /// <summary>A page of the destinations in <paramref name="scope" />, the read scope of the caller's permission.</summary>
    public async Task<TelemetryDestinationPage> LoadPageAsync(
        TenantReadScope scope,
        int pageNumber,
        int pageSize,
        CancellationToken ct)
    {
        // Items and totals share one filter, so every page agrees with the total.
        var filter = TelemetryDestinationFilters.ForList(scope);
        var count = await destinations.CountDocumentsAsync(filter, cancellationToken: ct);
        var items = await destinations.Find(filter)
            .SortBy(destination => destination.Name)
            .ThenBy(destination => destination.Id)
            .Skip(checked((pageNumber - 1) * pageSize))
            .Limit(pageSize)
            .ToListAsync(ct);
        return new TelemetryDestinationPage(items, count);
    }
}
