// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Driver;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Telemetry.Application.Destinations;
using Pole.Features.Telemetry.Application.Mongo;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.Telemetry.Domain;
using Pole.Workloads;

namespace Pole.Features.Telemetry.Application.Bindings;

public sealed class TelemetryRouteReads(
    IMongoCollection<TelemetryBinding> bindings,
    IMongoCollection<TelemetryGroupDefault> groupDefaults,
    LoadRegisteredResources loadResources,
    LoadRegisteredResourcesOfGroups loadGroups,
    BindableTelemetryResources bindable,
    TelemetryDestinationConnections connections
)
{
    /// <summary>The <see cref="LoadTelemetryRoutes" /> contract.</summary>
    public async Task<TelemetryRoutes> LoadAsync(CancellationToken ct)
    {
        var defaults = await groupDefaults.Find(TelemetryGroupDefaultFilters.OfAllTenants()).ToListAsync(ct);
        // After the defaults: a choice that is made in between then counts.
        var own = await bindings.Find(TelemetryBindingFilters.OfAllTenants()).ToListAsync(ct);
        var defaultsByTenant = defaults.ToLookup(item => item.TenantId, StringComparer.Ordinal);
        var ownByTenant = own.ToLookup(item => item.TenantId, StringComparer.Ordinal);

        var routes = new List<TelemetryRoute>();
        foreach (var tenantId in ownByTenant.Select(tenant => tenant.Key)
                     .Union(defaultsByTenant.Select(tenant => tenant.Key), StringComparer.Ordinal)
                     .Order(StringComparer.Ordinal))
            await AddTenantAsync(tenantId, [.. ownByTenant[tenantId]], [.. defaultsByTenant[tenantId]], routes, ct);

        var groups = defaults.Select(item => (item.TenantId, item.ResourceGroupId)).ToHashSet();
        // Also of a resource that is no longer registered: its last pods may still run.
        return new TelemetryRoutes(
            routes,
            [
                .. own.Where(binding => groups.Contains((binding.TenantId, binding.ResourceGroupId)))
                    .Select(binding => binding.ResourceId),
            ]);
    }

    private async Task AddTenantAsync(
        string tenantId,
        IReadOnlyList<TelemetryBinding> own,
        IReadOnlyList<TelemetryGroupDefault> defaults,
        List<TelemetryRoute> routes,
        CancellationToken ct)
    {
        var delivering = own.Where(binding => binding.Delivery is DestinationDelivery).ToArray();
        var registered = (await loadResources(
                new LoadRegisteredResourcesRequest(
                    tenantId,
                    [
                        .. delivering.Select(binding => new RegisteredResourceIdentity(
                            ResourceTypeId.Create(binding.ResourceType),
                            binding.ResourceId)),
                    ]),
                ct)).Where(resource => bindable.Contains(resource.ResourceTypeId.Value))
            .Select(resource => (resource.ResourceTypeId.Value, resource.ResourceId))
            .ToHashSet();
        var resources = delivering.Where(binding => registered.Contains((binding.ResourceType, binding.ResourceId)))
            .Select(binding => (Id: binding.ResourceId, Delivery: (DestinationDelivery)binding.Delivery))
            .ToLookup(item => item.Delivery.DestinationId, StringComparer.Ordinal);
        var choices = own.Select(binding => (binding.ResourceType, binding.ResourceId)).ToHashSet();
        var followed
            = (await loadGroups(
                new LoadRegisteredResourcesOfGroupsRequest(
                    tenantId,
                    [.. defaults.Select(item => item.ResourceGroupId)]),
                ct)).Where(resource => bindable.Contains(resource.ResourceTypeId.Value) &&
                !choices.Contains((resource.ResourceTypeId.Value, resource.ResourceId)))
            .Select(resource => resource.ResourceGroupId)
            .ToHashSet(StringComparer.Ordinal);
        var groups = defaults.Select(item => (Id: item.ResourceGroupId, item.Delivery))
            .ToLookup(item => item.Delivery.DestinationId, StringComparer.Ordinal);
        foreach (var destinationId in resources.Select(item => item.Key)
                     .Union(groups.Select(item => item.Key), StringComparer.Ordinal))
        {
            var reference = new TelemetryDestinationReference(tenantId, destinationId);
            // A destination can disappear between two reads. The change that removed it starts another read.
            if (await connections.DescribeAsync(reference, ct) is not { } description)
                continue;
            routes.Add(
                new TelemetryRoute(
                    tenantId,
                    description,
                    await connections.ReadCredentialsAsync(reference, ct),
                    Senders(resources[destinationId], signals => signals.Logs),
                    Senders(resources[destinationId], signals => signals.Metrics),
                    Senders(resources[destinationId], signals => signals.Traces),
                    Senders(groups[destinationId], signals => signals.Logs),
                    Senders(groups[destinationId], signals => signals.Metrics),
                    Senders(groups[destinationId], signals => signals.Traces),
                    resources.Contains(destinationId) ||
                    groups[destinationId].Any(group => followed.Contains(group.Id))));
        }
    }

    private static ImmutableArray<string> Senders(
        IEnumerable<(string Id, DestinationDelivery Delivery)> senders,
        Func<TelemetrySignals, bool> sends) =>
    [
        .. senders.Where(item => sends(item.Delivery.Signals)).Select(item => item.Id),
    ];
}
