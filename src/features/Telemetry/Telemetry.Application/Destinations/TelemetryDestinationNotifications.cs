// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Events.Abstractions;
using Pole.Features.Outbox.Contracts;
using Pole.Features.Telemetry.Domain;
using Pole.Features.Telemetry.Events;

namespace Pole.Features.Telemetry.Application.Destinations;

internal static class TelemetryDestinationNotifications
{
    internal static OutboxWrite Changed(TelemetryDestination destination, TelemetryDestinationChange change) =>
        OutboxWrite.Create(
            new TelemetryDestinationChangedEvent(
                destination.Id,
                destination.ResourceGroupId,
                destination.Revision,
                change,
                EventCore.Create(destination.TenantId)));
}
