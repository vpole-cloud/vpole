// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Events.Abstractions;
using Pole.Features.Outbox.Contracts;
using Pole.Features.Telemetry.Domain;
using Pole.Features.Telemetry.Events;

namespace Pole.Features.Telemetry.Application.Bindings;

internal static class EffectiveTelemetryNotifications
{
    internal static OutboxWrite Changed(TelemetryBinding binding) => Changed(
        binding.TenantId,
        binding.ResourceGroupId,
        new ResourceTelemetryScope(binding.ResourceType, binding.ResourceId));

    internal static OutboxWrite Changed(TelemetryGroupDefault groupDefault) => Changed(
        groupDefault.TenantId,
        groupDefault.ResourceGroupId,
        new ResourceGroupTelemetryScope());

    private static OutboxWrite Changed(
        string tenantId,
        string resourceGroupId,
        EffectiveTelemetryScope scope) => OutboxWrite.Create(
        new EffectiveTelemetryDestinationChangedEvent(resourceGroupId, scope, EventCore.Create(tenantId)));
}
