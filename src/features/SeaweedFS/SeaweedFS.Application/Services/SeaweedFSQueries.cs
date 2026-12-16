// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.SeaweedFS.Application.Mongo;
using Pole.Features.SeaweedFS.Domain;

namespace Pole.Features.SeaweedFS.Application.Services;

public sealed class SeaweedFSQueries(
    IMongoCollection<SeaweedFSService> services
)
{
    /// <summary>A user-facing page: <paramref name="scope" /> is the tenant and the groups the caller may list.</summary>
    public async Task<(IReadOnlyList<SeaweedFSService> Items, long Count)> PageAsync(
        TenantReadScope scope,
        string? search,
        int page,
        int size,
        CancellationToken ct)
    {
        var filter = SeaweedFSFilters.PublicList(scope, search);
        var count = await services.CountDocumentsAsync(filter, cancellationToken: ct);
        var items = await services.Find(filter)
            // Listed instances reserve their name, which is unique per tenant, so the partial tenant/name index
            // orders every page without an in-memory sort.
            .SortBy(x => x.Name)
            .Skip(checked((page - 1) * size))
            .Limit(size)
            .ToListAsync(ct);
        return (items, count);
    }
}
