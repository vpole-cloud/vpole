// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceConnections.Application.Mongo;
using Pole.Features.ResourceConnections.Domain;

namespace Pole.Features.ResourceConnections.Application.Connections;

/// <summary>
///     Finds the two groups of a connection the caller can see: its source's group first, then its destination's, both
///     stored when it was created. A connection with either group outside the read scope is reported with
///     <see cref="NotFound" />, the feature's own 404, and an operation on it needs its permission in both groups.
/// </summary>
internal sealed class ResourceConnectionGroupLocator(
    IMongoCollection<ResourceConnection> connections
) : IMultiGroupResourceNameLocator<ResourceConnection>
{
    public static ResourceNotFoundProblem NotFound { get; } = new(
        "resource-connections.not-found",
        "Connection not found",
        "connectionId");

    public async Task<IReadOnlyList<string>?> LocateAsync(
        TenantReadScope scope,
        string resourceId,
        CancellationToken cancellationToken)
    {
        var groups = await connections
            .Find(ResourceConnectionFilters.VisibleById(scope, resourceId))
            .Project(connection => new[] { connection.SourceResourceGroupId, connection.DestinationResourceGroupId })
            .FirstOrDefaultAsync(cancellationToken);
        return groups?.Distinct(StringComparer.Ordinal).ToArray();
    }

    public async Task<LocatedMultiGroupResource?> LocateByNameAsync(
        TenantReadScope scope,
        string name,
        CancellationToken cancellationToken)
    {
        var located = await connections
            .Find(ResourceConnectionFilters.VisibleByName(scope, name))
            .Project(connection => new
            {
                connection.Id,
                connection.SourceResourceGroupId,
                connection.DestinationResourceGroupId,
            })
            .FirstOrDefaultAsync(cancellationToken);
        return located is null
            ? null
            : new LocatedMultiGroupResource(
                located.Id,
                new[] { located.SourceResourceGroupId, located.DestinationResourceGroupId }
                    .Distinct(StringComparer.Ordinal)
                    .ToArray());
    }
}
