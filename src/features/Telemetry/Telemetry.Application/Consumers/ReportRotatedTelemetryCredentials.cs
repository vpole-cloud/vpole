// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.Secrets.Events;
using Pole.Features.Telemetry.Application.Destinations;

namespace Pole.Features.Telemetry.Application.Consumers;

public sealed class ReportRotatedTelemetryCredentials(
    TelemetryCredentialRotation rotation
) : IConsumer<SecretChangedEvent>
{
    public Task Consume(ConsumeContext<SecretChangedEvent> context) =>
        Handle(context.Message, context.CancellationToken);

    public Task Handle(SecretChangedEvent message, CancellationToken cancellationToken = default) =>
        message.Change is SecretRotated
            ? rotation.ReportAsync(
                message.EventCore.TenantId,
                message.ResourceGroupId,
                message.SecretId,
                cancellationToken)
            : Task.CompletedTask;
}
