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
    EffectiveTelemetryReads effective,
    TelemetryDestinationConnections connections
)
{
    /// <summary>The <see cref="LoadTelemetryRoutes" /> contract.</summary>
    public async Task<IReadOnlyList<TelemetryRoute>> LoadAsync(CancellationToken ct)
    {
        var bound = (await bindings.Find(TelemetryBindingFilters.DeliveringOfAllTenants())
            .Project(binding => new { binding.TenantId, binding.ResourceType, binding.ResourceId })
            .ToListAsync(ct)).ToLookup(binding => binding.TenantId, StringComparer.Ordinal);
        var groups = (await groupDefaults.Find(TelemetryGroupDefaultFilters.OfAllTenants())
            .Project(groupDefault => new { groupDefault.TenantId, groupDefault.ResourceGroupId })
            .ToListAsync(ct)).ToLookup(
            groupDefault => groupDefault.TenantId,
            item => item.ResourceGroupId,
            StringComparer.Ordinal);

        var routes = new List<TelemetryRoute>();
        foreach (var tenantId in bound.Select(tenant => tenant.Key)
                     .Union(groups.Select(tenant => tenant.Key), StringComparer.Ordinal)
                     .Order(StringComparer.Ordinal))
        {
            var own = await loadResources(
                new LoadRegisteredResourcesRequest(
                    tenantId,
                    [
                        .. bound[tenantId]
                            .Select(binding => new RegisteredResourceIdentity(
                                ResourceTypeId.Create(binding.ResourceType),
                                binding.ResourceId)),
                    ]),
                ct);
            var inherited = await loadGroups(
                new LoadRegisteredResourcesOfGroupsRequest(tenantId, [.. groups[tenantId]]),
                ct);
            var resources = own.Concat(inherited)
                .Where(resource => bindable.Contains(resource.ResourceTypeId.Value))
                .DistinctBy(resource => (resource.ResourceTypeId.Value, resource.ResourceId))
                .ToArray();
            await AddTenantAsync(tenantId, await effective.ResolveAsync(tenantId, resources, ct), routes, ct);
        }

        return routes;
    }

    private async Task AddTenantAsync(
        string tenantId,
        IReadOnlyList<ResourceTelemetry> resources,
        List<TelemetryRoute> routes,
        CancellationToken ct)
    {
        var deliveries = resources
            .Select(item => (item.Resource.ResourceId, (item.Effective as EffectiveDelivery)?.Delivery))
            .Where(item => item.Delivery is not null)
            .GroupBy(item => item.Delivery!.DestinationId, StringComparer.Ordinal);
        foreach (var destination in deliveries)
        {
            var reference = new TelemetryDestinationReference(tenantId, destination.Key);
            // A destination can disappear between two reads. The change that removed it starts another read.
            if (await connections.DescribeAsync(reference, ct) is not { } description)
                continue;
            routes.Add(
                new TelemetryRoute(
                    tenantId,
                    description,
                    await connections.ReadCredentialsAsync(reference, ct),
                    Senders(signals => signals.Logs),
                    Senders(signals => signals.Metrics),
                    Senders(signals => signals.Traces)));
            continue;

            ImmutableArray<string> Senders(Func<TelemetrySignals, bool> sends) =>
            [
                .. destination.Where(item => sends(item.Delivery!.Signals)).Select(item => item.ResourceId),
            ];
        }
    }
}
