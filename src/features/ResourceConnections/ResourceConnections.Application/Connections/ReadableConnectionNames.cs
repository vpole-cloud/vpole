// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceConnections.Application.Mongo;
using Pole.Features.ResourceConnections.Domain;

namespace Pole.Features.ResourceConnections.Application.Connections;

internal sealed class MongoReadableConnectionNames(
    IMongoCollection<ResourceConnection> connections,
    ITenantPermissionEvaluator permissions
)
{
    public async Task<IReadOnlyDictionary<string, string>> LoadAsync(
        string tenantId,
        IReadOnlyCollection<string> connectionIds,
        CancellationToken cancellationToken)
    {
        if (connectionIds.Count == 0)
            return new Dictionary<string, string>();

        var names = await connections
            .Find(
                ResourceConnectionFilters.VisibleByIds(
                    permissions.ReadScopeFor(ResourceConnectionsPermissions.Read),
                    tenantId,
                    connectionIds))
            .Project(connection => new { connection.Id, connection.Name })
            .ToListAsync(cancellationToken);
        return names.ToDictionary(item => item.Id, item => item.Name, StringComparer.Ordinal);
    }
}
