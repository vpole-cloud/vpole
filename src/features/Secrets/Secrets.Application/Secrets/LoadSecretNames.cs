// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Driver;
using Pole.Features.Secrets.Application.Mongo;
using Pole.Features.Secrets.Domain;

namespace Pole.Features.Secrets.Application.Secrets;

internal sealed class MongoLoadSecretNames(
    IMongoCollection<Secret> secrets
)
{
    public async Task<IReadOnlyDictionary<string, string>> InvokeAsync(
        string tenantId,
        IReadOnlyCollection<string> secretIds,
        CancellationToken cancellationToken = default)
    {
        if (secretIds.Count == 0)
            return ImmutableDictionary<string, string>.Empty;

        var found = await secrets.Find(SecretFilters.Identities(tenantId, secretIds))
            .Project(secret => new { secret.Id, secret.Name })
            .ToListAsync(cancellationToken);
        return found.ToDictionary(secret => secret.Id, secret => secret.Name, StringComparer.Ordinal);
    }
}
