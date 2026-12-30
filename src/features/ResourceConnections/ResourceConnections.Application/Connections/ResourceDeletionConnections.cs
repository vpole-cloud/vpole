// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceConnections.Application.Mongo;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Workloads;

namespace Pole.Features.ResourceConnections.Application.Connections;

internal sealed class MongoResourceDeletionConnections(
    IMongoCollection<ResourceConnection> connections,
    LoadRegisteredResources loadResources,
    ITenantPermissionEvaluator permissions
)
{
    public async Task<ResourceDeletionConnections> LoadAsync(
        ResourceDeletionConnectionsRequest request,
        CancellationToken cancellationToken)
    {
        // One read decides what is confirmed and what is shown, so they describe the same connections.
        var affected = await connections
            .Find(
                ResourceConnectionFilters.NotDeletingByResource(
                    request.TenantId,
                    request.ResourceType,
                    request.ResourceId))
            .ToListAsync(cancellationToken);
        var (visible, hiddenCount) = await DescribeAsync(request.TenantId, affected, cancellationToken);
        return new ResourceDeletionConnections(
            Confirmation(request, affected.Select(connection => connection.Id)),
            visible,
            hiddenCount);
    }

    /// <summary>The connections that the caller may read, with the names of their ends, and the number of the others.</summary>
    public async Task<(IReadOnlyList<ResourceDeletionConnection> Visible, int HiddenCount)> DescribeAsync(
        string tenantId,
        IReadOnlyCollection<ResourceConnection> affected,
        CancellationToken cancellationToken)
    {
        var scope = permissions.ReadScopeFor(ResourceConnectionsPermissions.Read);
        var visible = affected
            .Where(connection => scope.Includes(connection.SourceResourceGroupId) &&
                scope.Includes(connection.DestinationResourceGroupId))
            .OrderBy(connection => connection.Name, StringComparer.Ordinal)
            .ToArray();
        var ends = visible.SelectMany(connection => new[] { Source(connection), Destination(connection) })
            .Distinct()
            .ToArray();
        var names = ends.Length == 0
            ? []
            : (await loadResources(new LoadRegisteredResourcesRequest(tenantId, ends), cancellationToken)).ToDictionary(
                resource => new RegisteredResourceIdentity(resource.ResourceTypeId, resource.ResourceId),
                resource => resource.DisplayName);

        return ([
            .. visible.Select(connection => new ResourceDeletionConnection(
                connection.Id,
                connection.Name,
                Named(Source(connection)),
                Named(Destination(connection)))),
        ], affected.Count - visible.Length);

        ConnectedResource Named(RegisteredResourceIdentity resource) => new(
            resource.ResourceTypeId.Value,
            resource.ResourceId,
            names.GetValueOrDefault(resource));
    }

    public async Task<string?> ConfirmationAsync(
        ResourceDeletionConnectionsRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (!session.IsInTransaction)
            throw new InvalidOperationException("A deletion is confirmed in its own transaction.");
        return Confirmation(
            request,
            await connections
                .Find(
                    session,
                    ResourceConnectionFilters.NotDeletingByResource(
                        request.TenantId,
                        request.ResourceType,
                        request.ResourceId))
                .Project(connection => connection.Id)
                .ToListAsync(cancellationToken));
    }

    // A connection never changes what it connects, so its ID is enough. Its revision also moves when a policy is
    // applied, and that must not invalidate a confirmation.
    private static string? Confirmation(ResourceDeletionConnectionsRequest request, IEnumerable<string> connectionIds)
    {
        var ids = connectionIds.Order(StringComparer.Ordinal).ToArray();
        return ids.Length == 0
            ? null
            : Convert.ToHexStringLower(
                SHA256.HashData(Encoding.UTF8.GetBytes($"{request.ResourceId}:{string.Join(',', ids)}")));
    }

    private static RegisteredResourceIdentity Source(ResourceConnection connection) => new(
        ResourceTypeId.Create(connection.SourceResourceTypeId),
        connection.SourceResourceId);

    private static RegisteredResourceIdentity Destination(ResourceConnection connection) => new(
        ResourceTypeId.Create(connection.DestinationResourceTypeId),
        connection.DestinationResourceId);
}
