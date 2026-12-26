// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceConnections.Application.Mongo;
using Pole.Features.ResourceConnections.Domain;
using Pole.Workloads;

namespace Pole.Features.ResourceConnections.Application.Connections;

public delegate Task<ResourceConnection?> LoadResourceConnection(
    string tenantId,
    string connectionId,
    CancellationToken cancellationToken = default);

public sealed record ResourceConnectionPage(
    IReadOnlyList<ResourceConnection> Items,
    long TotalCount
);

/// <summary>A page of the connections in <paramref name="scope" />, the read scope of the caller's list permission.</summary>
public delegate Task<ResourceConnectionPage> LoadResourceConnectionsPage(
    TenantReadScope scope,
    int pageNumber,
    int pageSize,
    CancellationToken cancellationToken = default,
    ResourceTypeId? sourceType = null,
    string? sourceId = null);

/// <summary>
///     A page of the connections that start or end in one group. A connection with an end outside
///     <paramref name="scope" /> is left out and not counted.
/// </summary>
public delegate Task<ResourceConnectionPage> LoadResourceGroupConnectionsPage(
    TenantReadScope scope,
    string resourceGroupId,
    int pageNumber,
    int pageSize,
    CancellationToken cancellationToken = default);

internal sealed class MongoResourceConnectionReads(
    IMongoCollection<ResourceConnection> connections
)
{
    public async Task<ResourceConnection?> LoadOneAsync(
        string tenantId,
        string connectionId,
        CancellationToken cancellationToken = default) => await connections
        .Find(ResourceConnectionFilters.ByTenantAndId(tenantId, connectionId))
        .FirstOrDefaultAsync(cancellationToken);

    public Task<ResourceConnectionPage> LoadPageAsync(
        TenantReadScope scope,
        int pageNumber,
        int pageSize,
        CancellationToken cancellationToken = default,
        ResourceTypeId? sourceType = null,
        string? sourceId = null) => LoadPageAsync(
        ResourceConnectionFilters.ForList(scope, sourceType, sourceId),
        pageNumber,
        pageSize,
        cancellationToken);

    public Task<ResourceConnectionPage> LoadGroupPageAsync(
        TenantReadScope scope,
        string resourceGroupId,
        int pageNumber,
        int pageSize,
        CancellationToken cancellationToken = default) => LoadPageAsync(
        ResourceConnectionFilters.VisibleForGroup(scope, resourceGroupId),
        pageNumber,
        pageSize,
        cancellationToken);

    private async Task<ResourceConnectionPage> LoadPageAsync(
        FilterDefinition<ResourceConnection> filter,
        int pageNumber,
        int pageSize,
        CancellationToken cancellationToken)
    {
        // Items and totals share one filter, so every page agrees with the total.
        var count = await connections.CountDocumentsAsync(filter, cancellationToken: cancellationToken);
        var items = await connections.Find(filter)
            .SortBy(item => item.Name)
            .ThenBy(item => item.Id)
            .Skip(checked((pageNumber - 1) * pageSize))
            .Limit(pageSize)
            .ToListAsync(cancellationToken);
        return new ResourceConnectionPage(items, count);
    }
}
