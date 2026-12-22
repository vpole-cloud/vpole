// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.Secrets.Events;
using Pole.Features.Telemetry.Application.Destinations;

namespace Pole.Features.Telemetry.Application.Consumers;

/// <summary>
///     A new value, a detached grant and a restored grant all change what a destination's reader gets. The event does not
///     name the consumer of a grant, so a change of another consumer's grant is reported too, which is harmless.
/// </summary>
public sealed class ReportChangedTelemetryCredentials(
    TelemetryCredentialChanges changes
) : IConsumer<SecretChangedEvent>
{
    public Task Consume(ConsumeContext<SecretChangedEvent> context) =>
        Handle(context.Message, context.CancellationToken);

    public Task Handle(SecretChangedEvent message, CancellationToken cancellationToken = default) =>
        message.Change is SecretRotated or SecretBindingAdded or SecretBindingRemoved
            ? changes.ReportAsync(
                message.EventCore.TenantId,
                message.ResourceGroupId,
                message.SecretId,
                cancellationToken)
            : Task.CompletedTask;
}
