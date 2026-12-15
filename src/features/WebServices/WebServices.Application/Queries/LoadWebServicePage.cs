// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.WebServices.Application.Mongo;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application.Queries;

/// <summary>
///     A user-facing page. <paramref name="Scope" /> is the caller's read scope, already narrowed by any requested
///     resource group; items and the total count use the same filter.
/// </summary>
public sealed record WebServiceListQuery(
    TenantReadScope Scope,
    string? Search,
    int PageNumber,
    int PageSize
)
{
    public int Skip => checked((PageNumber - 1) * PageSize);
}

public sealed record WebServicePage(
    IReadOnlyList<WebService> Items,
    long TotalCount
);

public delegate Task<WebServicePage> LoadWebServicePage(
    WebServiceListQuery query,
    CancellationToken cancellationToken = default);

internal sealed class MongoLoadWebServicePage(
    IMongoCollection<WebService> webServices
)
{
    public async Task<WebServicePage> InvokeAsync(
        WebServiceListQuery query,
        CancellationToken cancellationToken = default)
    {
        var filter = WebServiceFilters.ForList(query);

        var count = await webServices.CountDocumentsAsync(filter, cancellationToken: cancellationToken);
        var items = await webServices.Find(filter)
            .SortBy(service => service.Name)
            .ThenBy(service => service.Id)
            .Skip(query.Skip)
            .Limit(query.PageSize)
            .ToListAsync(cancellationToken);
        return new WebServicePage(items, count);
    }
}
