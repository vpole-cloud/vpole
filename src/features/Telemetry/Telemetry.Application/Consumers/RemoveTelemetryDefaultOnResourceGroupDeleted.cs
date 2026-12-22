// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.ResourceGroups.Events;
using Pole.Features.Telemetry.Application.Bindings;

namespace Pole.Features.Telemetry.Application.Consumers;

public sealed class RemoveTelemetryDefaultOnResourceGroupDeleted(
    TelemetryBindingCleanup cleanup
) : IConsumer<ResourceGroupDeletedEvent>
{
    public Task Consume(ConsumeContext<ResourceGroupDeletedEvent> context) =>
        Handle(context.Message, context.CancellationToken);

    public Task Handle(ResourceGroupDeletedEvent message, CancellationToken cancellationToken = default) =>
        cleanup.RemoveForGroupAsync(message.EventCore.TenantId, message.ResourceGroupId, cancellationToken);
}
