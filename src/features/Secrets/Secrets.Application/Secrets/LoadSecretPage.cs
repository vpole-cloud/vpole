// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Secrets.Application.Mongo;
using Pole.Features.Secrets.Domain;
using Pole.Workloads;

namespace Pole.Features.Secrets.Application.Secrets;

/// <summary>A cursor page of the Secrets in <paramref name="scope" />, the tenant and groups the caller may list.</summary>
/// <param name="owner">Only the credentials that this resource manages.</param>
public delegate Task<SecretPageData> LoadSecretPage(
    TenantReadScope scope,
    SecretOwnerIdentity? owner,
    string? after,
    int pageSize,
    CancellationToken ct);

/// <summary>A resource that manages Secrets.</summary>
public sealed record SecretOwnerIdentity(
    ResourceTypeId ResourceType,
    string ResourceId
);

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
        SecretOwnerIdentity? owner,
        string? after,
        int pageSize,
        CancellationToken ct)
    {
        var filter = SecretFilters.Page(scope, after);
        if (owner is not null)
            filter &= ManagedSecretFilters.ManagedBy(owner);
        var page = await secrets.Find(filter).SortBy(x => x.Id).Limit(pageSize + 1).ToListAsync(ct);
        var items = page.Take(pageSize).ToArray();
        return new SecretPageData(items, page.Count > pageSize ? items[^1].Id : null);
    }
}
