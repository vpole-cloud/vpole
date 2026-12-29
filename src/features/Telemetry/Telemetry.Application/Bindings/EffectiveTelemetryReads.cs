// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Telemetry.Application.Mongo;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.Telemetry.Domain;
using Pole.Workloads;

namespace Pole.Features.Telemetry.Application.Bindings;

/// <summary>A resource's own binding, when it has one, and what results from it and the group's default.</summary>
public sealed record ResourceTelemetry(
    RegisteredResource Resource,
    TelemetryBinding? Binding,
    EffectiveTelemetry Effective
);

public sealed class EffectiveTelemetryReads(
    IMongoCollection<TelemetryBinding> bindings,
    IMongoCollection<TelemetryGroupDefault> groupDefaults,
    LoadRegisteredResources loadResources,
    BindableTelemetryResources bindable
)
{
    public async Task<TelemetryGroupDefault?> LoadGroupDefaultAsync(
        string tenantId,
        string resourceGroupId,
        CancellationToken ct) => await groupDefaults
        .Find(TelemetryGroupDefaultFilters.ForGroup(tenantId, resourceGroupId))
        .FirstOrDefaultAsync(ct);

    /// <summary>One answer per registered resource; an unknown or deleted resource is absent.</summary>
    public async Task<IReadOnlyList<ResourceTelemetry>> LoadAsync(
        string tenantId,
        IReadOnlyCollection<RegisteredResourceIdentity> identities,
        CancellationToken ct)
    {
        if (identities.Count == 0)
            return [];

        return await ResolveAsync(
            tenantId,
            await loadResources(new LoadRegisteredResourcesRequest(tenantId, identities), ct),
            ct);
    }

    /// <summary>One answer per resource. All of them belong to the tenant.</summary>
    public async Task<IReadOnlyList<ResourceTelemetry>> ResolveAsync(
        string tenantId,
        IReadOnlyCollection<RegisteredResource> resources,
        CancellationToken ct)
    {
        if (resources.Count == 0)
            return [];

        var own = (await bindings.Find(
                TelemetryBindingFilters.ForResources(
                    tenantId,
                    resources.GroupBy(resource => resource.ResourceTypeId.Value, resource => resource.ResourceId)))
            .ToListAsync(ct)).ToDictionary(binding => (binding.ResourceType, binding.ResourceId));
        var defaults = (await groupDefaults.Find(
                TelemetryGroupDefaultFilters.ForGroups(
                    tenantId,
                    resources.Select(resource => resource.ResourceGroupId).Distinct(StringComparer.Ordinal)))
            .ToListAsync(ct)).ToDictionary(groupDefault => groupDefault.ResourceGroupId, StringComparer.Ordinal);
        return
        [
            .. resources.Select(resource =>
            {
                var binding = own.GetValueOrDefault((resource.ResourceTypeId.Value, resource.ResourceId));
                return new ResourceTelemetry(
                    resource,
                    binding,
                    EffectiveTelemetry.Resolve(
                        binding?.Delivery,
                        defaults.GetValueOrDefault(resource.ResourceGroupId)?.Delivery));
            }),
        ];
    }

    /// <summary>What these resources have chosen themselves. One that follows its group is absent.</summary>
    public async Task<IReadOnlyDictionary<RegisteredResourceIdentity, TelemetryDelivery>> LoadOwnChoicesAsync(
        string tenantId,
        IReadOnlyCollection<RegisteredResource> resources,
        CancellationToken ct)
    {
        if (resources.Count == 0)
            return new Dictionary<RegisteredResourceIdentity, TelemetryDelivery>();

        var own = await bindings
            .Find(
                TelemetryBindingFilters.ForResources(
                    tenantId,
                    resources.GroupBy(resource => resource.ResourceTypeId.Value, resource => resource.ResourceId)))
            .Project(binding => new { binding.ResourceType, binding.ResourceId, binding.Delivery })
            .ToListAsync(ct);
        return own.ToDictionary(
            binding => new RegisteredResourceIdentity(ResourceTypeId.Create(binding.ResourceType), binding.ResourceId),
            binding => binding.Delivery);
    }

    /// <summary>The <see cref="LoadEffectiveTelemetryDestinations" /> contract.</summary>
    public async Task<IReadOnlyList<EffectiveTelemetryDestination>> LoadEffectiveAsync(
        LoadEffectiveTelemetryDestinationsRequest request,
        CancellationToken ct) =>
    [
        .. (await LoadAsync(
            request.TenantId,
            [
                .. request.Resources
                    .Where(resource => bindable.Contains(resource.ResourceType.Value))
                    .Distinct()
                    .Select(resource => new RegisteredResourceIdentity(resource.ResourceType, resource.ResourceId)),
            ],
            ct)).Select(item => new EffectiveTelemetryDestination(
            new TelemetryResourceIdentity(item.Resource.ResourceTypeId, item.Resource.ResourceId),
            item.Resource.ResourceGroupId,
            item.Effective switch
            {
                EffectiveDelivery(var delivery, var fromGroupDefault) => new TelemetryDelivered(
                    delivery.DestinationId,
                    new DeliveredTelemetrySignals(
                        delivery.Signals.Logs,
                        delivery.Signals.Metrics,
                        delivery.Signals.Traces),
                    fromGroupDefault ? TelemetryDeliverySource.ResourceGroup : TelemetryDeliverySource.Resource),
                EffectiveOptOut => new TelemetryOptedOut(),
                EffectiveNotConfigured => new TelemetryNotConfigured(),
            })),
    ];
}
