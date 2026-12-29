// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Telemetry.Application.Common;
using Pole.Features.Telemetry.Application.Destinations;
using Pole.Features.Telemetry.Application.Exporter;
using Pole.Features.Telemetry.Domain;
using Pole.Workloads;

namespace Pole.Features.Telemetry.Application.Bindings;

/// <summary>
///     Bindings and defaults for the caller. A destination in a group whose destinations the caller cannot read is
///     shown without its ID and name.
/// </summary>
public sealed class TelemetryBindingViews(
    EffectiveTelemetryReads effective,
    TelemetryDestinationReads destinations,
    TelemetryDeliveryReads deliveries,
    BindableTelemetryResources bindable,
    IGitOpsMutations git,
    ITenantPermissionEvaluator permissions
)
{
    /// <summary>Null when the resource is not registered any more.</summary>
    public async Task<ResourceTelemetryDto?> LoadAsync(
        string tenantId,
        string resourceType,
        string resourceId,
        CancellationToken ct)
    {
        var telemetry = (await effective.LoadAsync(
            tenantId,
            [new RegisteredResourceIdentity(ResourceTypeId.Create(resourceType), resourceId)],
            ct)).SingleOrDefault();
        var canSend = bindable.SignalsOf(resourceType);
        return telemetry is null
            ? null
            : new ResourceTelemetryDto(
                resourceType,
                resourceId,
                canSend.ToDto(),
                telemetry.Binding is { } binding ? await BindingAsync(binding, ct) : null,
                await EffectiveAsync(tenantId, telemetry.Effective, canSend, ct),
                await deliveries.LoadDroppedAsync(tenantId, resourceId, ct));
    }

    public async Task<TelemetryGroupDefaultDto> FromAsync(TelemetryGroupDefault groupDefault, CancellationToken ct)
    {
        var (destination, state) = await StateAsync(
            groupDefault.TenantId,
            groupDefault.Delivery.DestinationId,
            groupDefault.Delivery.Signals,
            ct);
        return new TelemetryGroupDefaultDto(
            groupDefault.Id,
            groupDefault.ResourceGroupId,
            destination,
            groupDefault.Delivery.Signals.ToDto(),
            state,
            groupDefault.Revision,
            groupDefault.Timestamps.CreatedAtUtc,
            groupDefault.Timestamps.UpdatedAtUtc);
    }

    private async Task<TelemetryBindingDto> BindingAsync(TelemetryBinding binding, CancellationToken ct) => new(
        binding.Id,
        binding.Delivery switch
        {
            DestinationDelivery delivery => new DestinationDeliveryDto(
                await ReferenceAsync(binding.TenantId, delivery.DestinationId, ct),
                delivery.Signals.ToDto()),
            OptedOutDelivery => new OptedOutDeliveryDto(),
        },
        binding.Revision,
        binding.Timestamps.CreatedAtUtc,
        binding.Timestamps.UpdatedAtUtc,
        await git.StatusAsync(
            new LoadGitResourceStatusRequest(binding.TenantId, TelemetryDeclarationKinds.Binding, binding.Id),
            ct));

    private async Task<EffectiveTelemetryDto> EffectiveAsync(
        string tenantId,
        EffectiveTelemetry telemetry,
        TelemetrySignals canSend,
        CancellationToken ct) => telemetry switch
    {
        EffectiveDelivery(var delivery, var fromGroupDefault) => await DeliveredAsync(
            tenantId,
            delivery,
            canSend,
            fromGroupDefault ? TelemetryDeliverySourceDto.ResourceGroup : TelemetryDeliverySourceDto.Resource,
            ct),
        EffectiveOptOut => new EffectiveOptedOutDto(),
        EffectiveNotConfigured => new EffectiveNotConfiguredDto(),
    };

    private async Task<EffectiveDeliveredDto> DeliveredAsync(
        string tenantId,
        DestinationDelivery delivery,
        TelemetrySignals canSend,
        TelemetryDeliverySourceDto source,
        CancellationToken ct)
    {
        // Signals of others at the same destination say nothing about this resource.
        var (destination, state) = await StateAsync(
            tenantId,
            delivery.DestinationId,
            delivery.Signals.And(canSend),
            ct);
        return new EffectiveDeliveredDto(destination, delivery.Signals.ToDto(), source, state);
    }

    private async Task<(TelemetryDestinationReferenceDto Destination, TelemetryDeliveryStateDto State)> StateAsync(
        string tenantId,
        string destinationId,
        TelemetrySignals signals,
        CancellationToken ct)
    {
        var destination = await ReferenceAsync(tenantId, destinationId, ct);
        var state = await deliveries.LoadAsync(tenantId, destinationId, signals, ct);
        return (destination, destination.Visible ? state : state.WithoutReason());
    }

    private async Task<TelemetryDestinationReferenceDto> ReferenceAsync(
        string tenantId,
        string destinationId,
        CancellationToken ct) =>
        await destinations.LoadAsync(tenantId, destinationId, ct) is { } destination && permissions.Has(
            TelemetryPermissions.DestinationsRead,
            destination.ResourceGroupId)
            ? new TelemetryDestinationReferenceDto(true, destination.Id, destination.Name)
            : new TelemetryDestinationReferenceDto(false, null, null);
}
