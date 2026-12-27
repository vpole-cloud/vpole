// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Secrets.Application.Mongo;
using Pole.Features.Secrets.Application.Secrets;
using Pole.Features.Secrets.Domain;

namespace Pole.Features.Secrets.Application.Bindings;

/// <summary>A cursor page of the Secrets in <paramref name="scope" /> that have a binding for the consumer.</summary>
public delegate Task<SecretPageData> LoadConsumerSecretPage(
    TenantReadScope scope,
    SecretConsumerIdentity consumer,
    string? after,
    int pageSize,
    CancellationToken ct);

internal sealed class MongoLoadConsumerSecretPage(
    IMongoCollection<Secret> secrets
)
{
    public async Task<SecretPageData> InvokeAsync(
        TenantReadScope scope,
        SecretConsumerIdentity consumer,
        string? after,
        int pageSize,
        CancellationToken ct)
    {
        var filter = SecretFilters.Page(scope, after) & SecretFilters.Consumer(
            scope.TenantId,
            consumer.ResourceType,
            consumer.ResourceId);
        var page = await secrets.Find(filter).SortBy(x => x.Id).Limit(pageSize + 1).ToListAsync(ct);
        var items = page.Take(pageSize).ToArray();
        return new SecretPageData(items, page.Count > pageSize ? items[^1].Id : null);
    }
}
