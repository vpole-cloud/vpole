// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.WebServices.Application.Mongo;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application.Releases;

/// <summary>A user-facing history read: a WebService outside <paramref name="Scope" /> has no history.</summary>
public sealed record WebServiceReleaseHistoryQuery(
    TenantReadScope Scope,
    string WebServiceId,
    int PageNumber,
    int PageSize
)
{
    public int Skip => checked((PageNumber - 1) * PageSize);
}

public sealed record WebServiceReleaseHistory(
    WebService WebService,
    IReadOnlyList<WebServiceRelease> Releases,
    long TotalCount
);

public delegate Task<WebServiceReleaseHistory?> LoadWebServiceReleaseHistory(
    WebServiceReleaseHistoryQuery query,
    CancellationToken cancellationToken = default);

internal sealed class MongoLoadWebServiceReleaseHistory(
    IMongoCollection<WebService> webServices,
    IMongoCollection<WebServiceRelease> releases
)
{
    public async Task<WebServiceReleaseHistory?> InvokeAsync(
        WebServiceReleaseHistoryQuery query,
        CancellationToken cancellationToken = default)
    {
        var webService = await webServices.Find(WebServiceFilters.VisibleById(query.Scope, query.WebServiceId))
            .FirstOrDefaultAsync(cancellationToken);
        if (webService is null)
            return null;

        var filter = WebServiceReleaseFilters.ByWebService(webService.TenantId, webService.Id);
        var count = await releases.CountDocumentsAsync(filter, cancellationToken: cancellationToken);
        var items = await releases.Find(filter)
            .SortByDescending(item => item.ResourceRevision)
            .Skip(query.Skip)
            .Limit(query.PageSize)
            .ToListAsync(cancellationToken);
        return new WebServiceReleaseHistory(webService, items, count);
    }
}
