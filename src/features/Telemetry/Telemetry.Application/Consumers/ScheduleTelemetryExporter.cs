// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.DeploymentTargets.Events;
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

/// <summary>
///     The first resource that follows a default can need the queues that the exporter had no room for. Every other one finds
///     the exporter ready, and the turn changes nothing.
/// </summary>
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

/// <summary>
///     A connected cluster gets its exporter. A closed address or enforcement that is no longer attested does not wait.
/// </summary>
public sealed class ScheduleExporterOnClusterChanged(
    TelemetryExporterTurns turns
) : IConsumer<DeploymentTargetCatalogChangedEvent>
{
    public Task Consume(ConsumeContext<DeploymentTargetCatalogChangedEvent> context) =>
        Handle(context.CancellationToken);

    public Task Handle(CancellationToken cancellationToken = default) =>
        turns.RecordChangeAsync(true, cancellationToken);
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
        // A binding that is replaced by one with fewer keys is announced as an added one.
        if (message.Change is SecretBindingRemoved or SecretBindingAdded && await destinations.AnyUsesSecretAsync(
                message.EventCore.TenantId,
                message.ResourceGroupId,
                message.SecretId,
                cancellationToken))
            await turns.RecordChangeAsync(true, cancellationToken);
    }
}
