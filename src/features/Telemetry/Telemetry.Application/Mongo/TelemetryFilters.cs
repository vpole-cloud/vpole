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

    internal static FilterDefinition<TelemetryDestination> ByName(string tenantId, string name) =>
        Filter.ForTenant(tenantId) & Filter.Eq(destination => destination.Name, name);

    /// <summary>A destination the caller can see: within the read scope's tenant and groups.</summary>
    internal static FilterDefinition<TelemetryDestination> VisibleById(TenantReadScope scope, string id) =>
        ForList(scope) & Filter.Eq(destination => destination.Id, id);

    /// <summary>The destinations the caller may list.</summary>
    internal static FilterDefinition<TelemetryDestination> ForList(TenantReadScope scope) => Filter.ForReadScope(scope);

    internal static FilterDefinition<TelemetryDestination> InIsolationScope(
        string tenantId,
        string resourceGroupId,
        string isolationScopeId) => Filter.ForTenant(tenantId) &
        Filter.Eq(destination => destination.ResourceGroupId, resourceGroupId) & Filter.Eq(
            destination => destination.IsolationScopeId,
            isolationScopeId);

    /// <summary>The destinations of a Secret's group whose settings reference the Secret.</summary>
    internal static FilterDefinition<TelemetryDestination> UsingSecret(
        string tenantId,
        string resourceGroupId,
        string secretId) => Filter.ForTenant(tenantId) &
        Filter.Eq(destination => destination.ResourceGroupId, resourceGroupId) & Filter.Or(
            Filter.ElemMatch(
                destination => ((ExternalTelemetrySettings)destination.Settings).Headers,
                header => header.Value.SecretId == secretId),
            Filter.Eq(
                destination =>
                    ((CustomCaTls)((ExternalTelemetrySettings)destination.Settings).Tls).Certificate.SecretId,
                secretId));
}

internal static class TelemetryBindingFilters
{
    private static FilterDefinitionBuilder<TelemetryBinding> Filter => Builders<TelemetryBinding>.Filter;

    internal static FilterDefinition<TelemetryBinding> ById(string tenantId, string id) =>
        Filter.ForTenant(tenantId) & Filter.Eq(binding => binding.Id, id);

    internal static FilterDefinition<TelemetryBinding> ByDeclarationName(string tenantId, string name) =>
        Filter.ForTenant(tenantId) & Filter.Eq(binding => binding.DeclarationName, name);

    internal static FilterDefinition<TelemetryBinding> ForResource(
        string tenantId,
        string resourceType,
        string resourceId) => Filter.ForTenant(tenantId) & Filter.Eq(binding => binding.ResourceType, resourceType) &
        Filter.Eq(binding => binding.ResourceId, resourceId);

    internal static FilterDefinition<TelemetryBinding> ForResources(
        string tenantId,
        IEnumerable<IGrouping<string, string>> idsByType) => Filter.ForTenant(tenantId) & Filter.Or(
        idsByType.Select(ids => Filter.Eq(binding => binding.ResourceType, ids.Key) &
            Filter.In(binding => binding.ResourceId, ids)));

    internal static FilterDefinition<TelemetryBinding> AtRevision(TelemetryBinding binding) =>
        ForResource(binding.TenantId, binding.ResourceType, binding.ResourceId) &
        Filter.Eq(stored => stored.Revision, binding.Revision);

    /// <summary>For the exporter that all tenants share.</summary>
    internal static FilterDefinition<TelemetryBinding> DeliveringOfAllTenants() =>
        Filter.OfType<TelemetryDelivery, DestinationDelivery>(binding => binding.Delivery);

    internal static FilterDefinition<TelemetryBinding> ToDestination(string tenantId, string destinationId) =>
        Filter.ForTenant(tenantId) & Filter.Eq(
            binding => ((DestinationDelivery)binding.Delivery).DestinationId,
            destinationId);
}

internal static class TelemetryExporterScheduleFilters
{
    private static FilterDefinitionBuilder<TelemetryExporterSchedule> Filter =>
        Builders<TelemetryExporterSchedule>.Filter;

    internal static FilterDefinition<TelemetryExporterSchedule> Only() => Filter.Eq(
        schedule => schedule.Id,
        TelemetryExporterSchedule.OnlyId);

    internal static FilterDefinition<TelemetryExporterSchedule> AtRevision(TelemetryExporterSchedule schedule) =>
        Only() & Filter.Eq(stored => stored.Revision, schedule.Revision);
}

internal static class TelemetryGroupDefaultFilters
{
    private static FilterDefinitionBuilder<TelemetryGroupDefault> Filter => Builders<TelemetryGroupDefault>.Filter;

    internal static FilterDefinition<TelemetryGroupDefault> ForGroup(string tenantId, string resourceGroupId) =>
        Filter.ForTenant(tenantId) & Filter.Eq(groupDefault => groupDefault.ResourceGroupId, resourceGroupId);

    internal static FilterDefinition<TelemetryGroupDefault> ForGroups(
        string tenantId,
        IEnumerable<string> resourceGroupIds) => Filter.ForTenant(tenantId) & Filter.In(
        groupDefault => groupDefault.ResourceGroupId,
        resourceGroupIds);

    internal static FilterDefinition<TelemetryGroupDefault> AtRevision(TelemetryGroupDefault groupDefault) =>
        ForGroup(groupDefault.TenantId, groupDefault.ResourceGroupId) & Filter.Eq(
            stored => stored.Revision,
            groupDefault.Revision);

    /// <summary>For the exporter that all tenants share.</summary>
    internal static FilterDefinition<TelemetryGroupDefault> OfAllTenants() => Filter.Empty;

    internal static FilterDefinition<TelemetryGroupDefault> ToDestination(string tenantId, string destinationId) =>
        Filter.ForTenant(tenantId) & Filter.Eq(groupDefault => groupDefault.Delivery.DestinationId, destinationId);
}
