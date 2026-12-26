// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.ResourceGroups.Events;
using Pole.Features.Secrets.Events;
using Pole.Features.Telemetry.Application.Bindings;
using Pole.Features.Telemetry.Application.Destinations;
using Pole.Features.Telemetry.Application.Exporter;
using Pole.Features.Telemetry.Events;

namespace Pole.Features.Telemetry.Application.Consumers;

public sealed class ScheduleExporterOnDestinationChanged(
    TelemetryExporterTurns turns
) : IConsumer<TelemetryDestinationChangedEvent>
{
    public Task Consume(ConsumeContext<TelemetryDestinationChangedEvent> context) =>
        turns.RecordChangeAsync(false, context.CancellationToken);
}

public sealed class ScheduleExporterOnEffectiveDestinationChanged(
    TelemetryExporterTurns turns
) : IConsumer<EffectiveTelemetryDestinationChangedEvent>
{
    public Task Consume(ConsumeContext<EffectiveTelemetryDestinationChangedEvent> context) =>
        turns.RecordChangeAsync(false, context.CancellationToken);
}

/// <summary>A new resource can follow the default of its group without a binding of its own.</summary>
public sealed class ScheduleExporterOnResourceRegistered(
    TelemetryExporterTurns turns,
    BindableTelemetryResources bindable
) : IConsumer<ResourceRegisteredEvent>
{
    public Task Consume(ConsumeContext<ResourceRegisteredEvent> context) =>
        bindable.Contains(context.Message.ResourceType)
            ? turns.RecordChangeAsync(false, context.CancellationToken)
            : Task.CompletedTask;
}

public sealed class ScheduleExporterOnResourceUnregistered(
    TelemetryExporterTurns turns,
    BindableTelemetryResources bindable
) : IConsumer<ResourceUnregisteredEvent>
{
    public Task Consume(ConsumeContext<ResourceUnregisteredEvent> context) =>
        bindable.Contains(context.Message.ResourceType)
            ? turns.RecordChangeAsync(false, context.CancellationToken)
            : Task.CompletedTask;
}

/// <summary>The exporter must not keep a value that its destination may no longer read.</summary>
public sealed class ScheduleExporterOnSecretAccessRevoked(
    TelemetryExporterTurns turns,
    TelemetryDestinationReads destinations
) : IConsumer<SecretChangedEvent>
{
    public Task Consume(ConsumeContext<SecretChangedEvent> context) =>
        Handle(context.Message, context.CancellationToken);

    public async Task Handle(SecretChangedEvent message, CancellationToken cancellationToken = default)
    {
        if (message.Change is SecretBindingRemoved && await destinations.AnyUsesSecretAsync(
                message.EventCore.TenantId,
                message.ResourceGroupId,
                message.SecretId,
                cancellationToken))
            await turns.RecordChangeAsync(true, cancellationToken);
    }
}
