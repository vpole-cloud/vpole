// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.ResourceGroups.Events;
using Pole.Features.Telemetry.Application.Bindings;

namespace Pole.Features.Telemetry.Application.Consumers;

public sealed class RemoveTelemetryBindingOnResourceUnregistered(
    TelemetryBindingCleanup cleanup
) : IConsumer<ResourceUnregisteredEvent>
{
    public Task Consume(ConsumeContext<ResourceUnregisteredEvent> context) =>
        Handle(context.Message, context.CancellationToken);

    public Task Handle(ResourceUnregisteredEvent message, CancellationToken cancellationToken = default) =>
        cleanup.RemoveForResourceAsync(
            message.EventCore.TenantId,
            message.ResourceType,
            message.ResourceId,
            cancellationToken);
}
