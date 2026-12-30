// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceConnections.Domain;
using Pole.Workloads;

namespace Pole.Features.ResourceConnections.Application.Mongo;

internal static class ResourceConnectionTombstoneFilters
{
    public static FilterDefinition<ResourceConnectionCleanupTombstone> ByTenantAndId(
        string tenantId,
        string connectionId) => Builders<ResourceConnectionCleanupTombstone>.Filter.And(
        Builders<ResourceConnectionCleanupTombstone>.Filter.Eq(item => item.TenantId, tenantId),
        Builders<ResourceConnectionCleanupTombstone>.Filter.Eq(item => item.Id, connectionId));

    public static FilterDefinition<ResourceConnectionCleanupTombstone> AfterId(string? id) => id is null
        ? Builders<ResourceConnectionCleanupTombstone>.Filter.Empty
        : Builders<ResourceConnectionCleanupTombstone>.Filter.Gt(item => item.Id, id);
}

internal static class ResourceConnectionFilters
{
    /// <summary>
    ///     The connections a caller may read: a connection belongs to both its source's and its destination's group, so
    ///     both must lie in the read scope.
    /// </summary>
    public static FilterDefinition<ResourceConnection> InReadScope(TenantReadScope scope) =>
        Builders<ResourceConnection>.Filter.InReadScope(
            scope,
            item => item.SourceResourceGroupId,
            item => item.DestinationResourceGroupId);

    /// <summary>A connection the caller can see.</summary>
    public static FilterDefinition<ResourceConnection> VisibleById(TenantReadScope scope, string connectionId) =>
        InReadScope(scope) & Builders<ResourceConnection>.Filter.Eq(item => item.Id, connectionId);

    /// <summary>Those of the given connections that the caller can see.</summary>
    public static FilterDefinition<ResourceConnection> VisibleByIds(
        TenantReadScope scope,
        string tenantId,
        IReadOnlyCollection<string> connectionIds) => InReadScope(scope) &
        Builders<ResourceConnection>.Filter.Eq(item => item.TenantId, tenantId) &
        Builders<ResourceConnection>.Filter.In(item => item.Id, connectionIds);

    /// <summary>A connection the caller can see, by its name.</summary>
    public static FilterDefinition<ResourceConnection> VisibleByName(TenantReadScope scope, string name) =>
        InReadScope(scope) & Builders<ResourceConnection>.Filter.Eq(item => item.Name, name);

    /// <summary>The connections a caller may list, optionally of one exact source.</summary>
    public static FilterDefinition<ResourceConnection> ForList(
        TenantReadScope scope,
        ResourceTypeId? sourceType,
        string? sourceId) => sourceType is { } type
        ? InReadScope(scope) & Builders<ResourceConnection>.Filter.Eq(item => item.SourceResourceTypeId, type.Value) &
        Builders<ResourceConnection>.Filter.Eq(item => item.SourceResourceId, sourceId)
        : InReadScope(scope);

    /// <summary>The connections a caller may list that start or end in one group.</summary>
    public static FilterDefinition<ResourceConnection> VisibleForGroup(TenantReadScope scope, string resourceGroupId) =>
        InReadScope(scope) & Builders<ResourceConnection>.Filter.Or(
            Builders<ResourceConnection>.Filter.Eq(item => item.SourceResourceGroupId, resourceGroupId),
            Builders<ResourceConnection>.Filter.Eq(item => item.DestinationResourceGroupId, resourceGroupId));

    public static FilterDefinition<ResourceConnection> ByName(string tenantId, string name) =>
        ByTenant(tenantId) & Builders<ResourceConnection>.Filter.Eq(item => item.Name, name);

    public static FilterDefinition<ResourceConnection> AtPlanningVersion(
        string tenantId,
        ResourceConnectionPlanningVersion version) => AtRevision(tenantId, version.ConnectionId, version.Revision) &
        Builders<ResourceConnection>.Filter.Eq(item => item.ReferenceFence, version.ReferenceFence);

    public static FilterDefinition<ResourceConnection> All() => Builders<ResourceConnection>.Filter.Empty;

    public static FilterDefinition<ResourceConnection> AfterId(string? id) =>
        id is null ? All() : Builders<ResourceConnection>.Filter.Gt(item => item.Id, id);

    public static FilterDefinition<ResourceConnection> ByTenant(string tenantId) =>
        Builders<ResourceConnection>.Filter.Eq(item => item.TenantId, tenantId);

    public static FilterDefinition<ResourceConnection> ByTenantAndId(string tenantId, string connectionId) =>
        Builders<ResourceConnection>.Filter.And(
            ByTenant(tenantId),
            Builders<ResourceConnection>.Filter.Eq(item => item.Id, connectionId));

    public static FilterDefinition<ResourceConnection> AtRevision(
        string tenantId,
        string connectionId,
        long revision) => Builders<ResourceConnection>.Filter.And(
        ByTenantAndId(tenantId, connectionId),
        Builders<ResourceConnection>.Filter.Eq(item => item.Revision, revision));

    /// <summary>The connections that deleting the resource closes, also those that another deletion suspended.</summary>
    public static FilterDefinition<ResourceConnection> NotDeletingByResource(
        string tenantId,
        ResourceTypeId resourceType,
        string resourceId) => ByResource(tenantId, resourceType, resourceId) &
        !Builders<ResourceConnection>.Filter.OfType<ResourceConnectionLifecycle, DeletingResourceConnection>(item =>
            item.Lifecycle);

    public static FilterDefinition<ResourceConnection> ByResource(
        string tenantId,
        ResourceTypeId resourceType,
        string resourceId) => Builders<ResourceConnection>.Filter.And(
        ByTenant(tenantId),
        Builders<ResourceConnection>.Filter.Or(
            Builders<ResourceConnection>.Filter.And(
                Builders<ResourceConnection>.Filter.Eq(item => item.SourceResourceTypeId, resourceType.Value),
                Builders<ResourceConnection>.Filter.Eq(item => item.SourceResourceId, resourceId)),
            Builders<ResourceConnection>.Filter.And(
                Builders<ResourceConnection>.Filter.Eq(item => item.DestinationResourceTypeId, resourceType.Value),
                Builders<ResourceConnection>.Filter.Eq(item => item.DestinationResourceId, resourceId))));
}
