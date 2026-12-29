// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Telemetry.Application.Mongo;
using Pole.Features.Telemetry.Domain;
using Pole.Workloads;

namespace Pole.Features.Telemetry.Application.Destinations;

/// <summary>A resource or a group default that has chosen a destination.</summary>
/// <param name="ResourceGroupId">The group of the user. It can be hidden from who sees the destination.</param>
/// <param name="Resource">Null for the default of the group.</param>
public sealed record TelemetryDestinationUser(
    string DestinationId,
    string ResourceGroupId,
    TelemetrySignals Signals,
    RegisteredResourceIdentity? Resource
);

public sealed class TelemetryDestinationUsers(
    IMongoCollection<TelemetryBinding> bindings,
    IMongoCollection<TelemetryGroupDefault> groupDefaults
)
{
    /// <summary>
    ///     All users of each destination, also those that the caller may not see. Two queries, however many destinations
    ///     there are. The defaults come first.
    /// </summary>
    public async Task<ILookup<string, TelemetryDestinationUser>> LoadAsync(
        string tenantId,
        IReadOnlyCollection<string> destinationIds,
        CancellationToken ct)
    {
        if (destinationIds.Count == 0)
            return Array.Empty<TelemetryDestinationUser>().ToLookup(user => user.DestinationId);

        var defaults = await groupDefaults.Find(TelemetryGroupDefaultFilters.ToDestinations(tenantId, destinationIds))
            .Project(groupDefault => new { groupDefault.ResourceGroupId, groupDefault.Delivery })
            .ToListAsync(ct);
        var resources = await bindings.Find(TelemetryBindingFilters.ToDestinations(tenantId, destinationIds))
            .Project(binding => new
            {
                binding.ResourceGroupId,
                binding.ResourceType,
                binding.ResourceId,
                binding.Delivery,
            })
            .ToListAsync(ct);
        return defaults.OrderBy(item => item.ResourceGroupId, StringComparer.Ordinal)
            .Select(item => new TelemetryDestinationUser(
                item.Delivery.DestinationId,
                item.ResourceGroupId,
                item.Delivery.Signals,
                null))
            .Concat(
                from item in resources
                    .OrderBy(item => item.ResourceType, StringComparer.Ordinal)
                    .ThenBy(item => item.ResourceId, StringComparer.Ordinal)
                let delivery = item.Delivery as DestinationDelivery
                where delivery is not null
                select new TelemetryDestinationUser(
                    delivery.DestinationId,
                    item.ResourceGroupId,
                    delivery.Signals,
                    new RegisteredResourceIdentity(ResourceTypeId.Create(item.ResourceType), item.ResourceId)))
            .ToLookup(user => user.DestinationId, StringComparer.Ordinal);
    }
}
