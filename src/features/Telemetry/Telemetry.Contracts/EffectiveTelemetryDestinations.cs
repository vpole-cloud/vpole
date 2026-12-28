// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Workloads;

namespace Pole.Features.Telemetry.Contracts;

public sealed record TelemetryResourceIdentity(
    ResourceTypeId ResourceType,
    string ResourceId
);

public sealed record LoadEffectiveTelemetryDestinationsRequest(
    string TenantId,
    IReadOnlyCollection<TelemetryResourceIdentity> Resources
);

/// <summary>Which signals a destination receives, or a resource type can send. At least one is set.</summary>
public sealed record DeliveredTelemetrySignals(
    bool Logs,
    bool Metrics,
    bool Traces
);

public enum TelemetryDeliverySource
{
    /// <summary>The resource has its own binding.</summary>
    Resource,

    /// <summary>The resource has no binding and follows its group's default.</summary>
    ResourceGroup,
}

/// <summary>Where the telemetry of a resource goes now.</summary>
public closed record EffectiveTelemetryDelivery;

public sealed record TelemetryDelivered(
    string DestinationId,
    DeliveredTelemetrySignals Signals,
    TelemetryDeliverySource Source
) : EffectiveTelemetryDelivery;

/// <summary>The resource refuses its group's default, also when the group has none.</summary>
public sealed record TelemetryOptedOut : EffectiveTelemetryDelivery;

/// <summary>Neither the resource nor its group has a destination.</summary>
public sealed record TelemetryNotConfigured : EffectiveTelemetryDelivery;

public sealed record EffectiveTelemetryDestination(
    TelemetryResourceIdentity Resource,
    string ResourceGroupId,
    EffectiveTelemetryDelivery Delivery
);

/// <summary>
///     The current answer for each resource that is registered in the tenant and has a bindable type; others are absent.
///     Read it again after an <c>effective-destination-changed</c> event. It does no authorization.
/// </summary>
public delegate Task<IReadOnlyList<EffectiveTelemetryDestination>> LoadEffectiveTelemetryDestinations(
    LoadEffectiveTelemetryDestinationsRequest request,
    CancellationToken cancellationToken = default);

public static class EffectiveTelemetryDestinationExtensions
{
    /// <summary>Whether the telemetry of this one resource goes anywhere now.</summary>
    public static async Task<bool> HasDestinationAsync(
        this LoadEffectiveTelemetryDestinations load,
        string tenantId,
        ResourceTypeId resourceType,
        string resourceId,
        CancellationToken cancellationToken = default) => (await load(
        new LoadEffectiveTelemetryDestinationsRequest(
            tenantId,
            [new TelemetryResourceIdentity(resourceType, resourceId)]),
        cancellationToken)).Any(result => result.Delivery is TelemetryDelivered);
}
