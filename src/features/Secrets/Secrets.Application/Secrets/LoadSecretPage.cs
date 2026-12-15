// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Secrets.Application.Mongo;
using Pole.Features.Secrets.Domain;

namespace Pole.Features.Secrets.Application.Secrets;

/// <summary>A cursor page of the Secrets in <paramref name="scope" />, the tenant and groups the caller may list.</summary>
public delegate Task<SecretPageData> LoadSecretPage(
    TenantReadScope scope,
    string? after,
    int pageSize,
    CancellationToken ct);

public sealed record SecretPageData(
    Secret[] Items,
    string? NextCursor
);

internal sealed class MongoLoadSecretPage(
    IMongoCollection<Secret> secrets
)
{
    public async Task<SecretPageData> InvokeAsync(
        TenantReadScope scope,
        string? after,
        int pageSize,
        CancellationToken ct)
    {
        var filter = SecretFilters.Page(scope, after);
        var page = await secrets.Find(filter).SortBy(x => x.Id).Limit(pageSize + 1).ToListAsync(ct);
        var items = page.Take(pageSize).ToArray();
        return new SecretPageData(items, page.Count > pageSize ? items[^1].Id : null);
    }
}
