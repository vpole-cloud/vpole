// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Secrets.Application.Mongo;
using Pole.Features.Secrets.Domain;

namespace Pole.Features.Secrets.Application.Projections;

public delegate Task<IReadOnlyList<SecretProjection>> LoadSecretProjections(
    string tenantId,
    string secretId,
    CancellationToken ct);

/// <summary>The projections of the given bindings. The Secrets that own them narrow the search.</summary>
public delegate Task<IReadOnlyList<SecretProjection>> LoadBindingProjections(
    string tenantId,
    IReadOnlyCollection<string> secretIds,
    IReadOnlyCollection<string> bindingIds,
    CancellationToken ct);

internal sealed class MongoLoadSecretProjections(
    IMongoCollection<SecretProjection> projections
)
{
    public async Task<IReadOnlyList<SecretProjection>> InvokeAsync(
        string tenantId,
        string secretId,
        CancellationToken ct) => await projections
        .Find(SecretProjectionFilters.ForSecret(tenantId, secretId))
        .ToListAsync(ct);

    public async Task<IReadOnlyList<SecretProjection>> LoadForBindingsAsync(
        string tenantId,
        IReadOnlyCollection<string> secretIds,
        IReadOnlyCollection<string> bindingIds,
        CancellationToken ct) => bindingIds.Count == 0
        ? []
        : await projections.Find(SecretProjectionFilters.ForBindings(tenantId, secretIds, bindingIds))
            .SortBy(projection => projection.Id)
            .ToListAsync(ct);
}
