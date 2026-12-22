// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Telemetry.Domain;

namespace Pole.Features.Telemetry.Application.Mongo;

internal static class TelemetryDestinationFilters
{
    private static FilterDefinitionBuilder<TelemetryDestination> Filter => Builders<TelemetryDestination>.Filter;

    internal static FilterDefinition<TelemetryDestination> ById(string tenantId, string id) =>
        Filter.ForTenant(tenantId) & Filter.Eq(destination => destination.Id, id);

    internal static FilterDefinition<TelemetryDestination> AtRevision(
        string tenantId,
        string id,
        long revision) => ById(tenantId, id) & Filter.Eq(destination => destination.Revision, revision);

    /// <summary>A destination the caller can see: within the read scope's tenant and groups.</summary>
    internal static FilterDefinition<TelemetryDestination> VisibleById(TenantReadScope scope, string id) =>
        ForList(scope) & Filter.Eq(destination => destination.Id, id);

    /// <summary>The destinations the caller may list.</summary>
    internal static FilterDefinition<TelemetryDestination> ForList(TenantReadScope scope) => Filter.ForReadScope(scope);

    internal static FilterDefinition<TelemetryDestination> InIsolationScope(
        string tenantId,
        string resourceGroupId,
        string isolationScopeId) => Filter.ForTenant(tenantId) &
        Filter.Eq(destination => destination.ResourceGroupId, resourceGroupId) &
        Filter.Eq(destination => destination.IsolationScopeId, isolationScopeId);
}
