// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.GitProviders.Application.Mongo;
using Pole.Features.GitProviders.Domain;

namespace Pole.Features.GitProviders.Application.Connections;

/// <summary>
///     Writes the connection in the transaction that makes a GitOps source use it, so that a simultaneous disconnect
///     conflicts. False when the connection is gone.
/// </summary>
public delegate Task<bool> FenceGitSourceConnection(
    string tenantId,
    string connectionId,
    IClientSessionHandle session,
    CancellationToken cancellationToken);

internal sealed class MongoFenceGitSourceConnection(
    IMongoCollection<GitProviderConnection> connections
)
{
    public async Task<bool> InvokeAsync(
        string tenantId,
        string connectionId,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (!session.IsInTransaction)
            throw new InvalidOperationException("Connection fencing requires a caller-owned transaction.");

        var fenced = await connections.UpdateOneAsync(
            session,
            GitProviderFilters.GitHubConnectionByTenantAndId(tenantId, connectionId),
            Builders<GitProviderConnection>.Update.Inc(item => item.GitSourceFence, 1),
            cancellationToken: cancellationToken);
        return fenced.MatchedCount == 1;
    }
}
