// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Telemetry.Application.Destinations;
using Pole.Features.Telemetry.Domain;

namespace Pole.Features.Telemetry.Application.Common;

/// <summary><see cref="GitOps" /> is set when a GitOps source manages the destination.</summary>
/// <param name="Delivery">Null in the answer to a change: it says nothing about data yet.</param>
public sealed record TelemetryDestinationDto(
    string Id,
    string Name,
    string ResourceGroupId,
    string IsolationScopeId,
    TelemetryDestinationSettingsDto Settings,
    long Revision,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    TelemetryDeliveryStateDto? Delivery = null,
    GitResourceStatus? GitOps = null,
    TelemetryDestinationUsageDto? UsedBy = null
)
{
    public static TelemetryDestinationDto From(
        TelemetryDestination destination,
        GitResourceStatus? gitOps = null,
        TelemetryDeliveryStateDto? delivery = null,
        TelemetryDestinationUsageDto? usedBy = null) => new(
        destination.Id,
        destination.Name,
        destination.ResourceGroupId,
        destination.IsolationScopeId,
        destination.Settings.ToDto(),
        destination.Revision,
        destination.Timestamps.CreatedAtUtc,
        destination.Timestamps.UpdatedAtUtc,
        delivery,
        gitOps,
        usedBy);
}

/// <summary>Who sends to a destination, for the caller.</summary>
/// <param name="GroupDefaults">How many groups use the destination by default.</param>
/// <param name="FirstGroupIds">At most <see cref="MaximumGroupIds" /> of these groups.</param>
/// <param name="Resources">How many resources have chosen the destination themselves.</param>
/// <param name="HiddenUsers">
///     Somebody uses the destination in a group whose bindings the caller may not read. How many and where is not shown.
/// </param>
public sealed record TelemetryDestinationUsageDto(
    int GroupDefaults,
    IReadOnlyList<string> FirstGroupIds,
    int Resources,
    bool HiddenUsers
)
{
    public const int MaximumGroupIds = 3;

    public static TelemetryDestinationUsageDto From(IEnumerable<TelemetryDestinationUser> users, TenantReadScope scope)
    {
        var byVisibility = users.ToLookup(user => scope.Includes(user.ResourceGroupId));
        var groups = byVisibility[true].Where(user => user.Resource is null).ToArray();
        return new TelemetryDestinationUsageDto(
            groups.Length,
            [.. groups.Take(MaximumGroupIds).Select(user => user.ResourceGroupId)],
            byVisibility[true].Count(user => user.Resource is not null),
            byVisibility[false].Any());
    }
}
