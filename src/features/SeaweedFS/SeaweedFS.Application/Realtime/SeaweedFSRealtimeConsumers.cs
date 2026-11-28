// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.Events.Abstractions;
using Pole.Features.Realtime.Contracts;
using Pole.Features.ResourceDeployments.Events;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Events;

namespace Pole.Features.SeaweedFS.Application.Realtime;

public static class SeaweedFSRealtime
{
    public const string Topic = "seaweedfs";
}

/// <summary>Invalidates SeaweedFS reads; hints carry identities and revisions, never names or bucket details.</summary>
public sealed class NotifySeaweedFSChangedConsumer(
    PublishRealtimeChange publish
) : IConsumer<SeaweedFSServiceCreatedEvent>, IConsumer<SeaweedFSServiceChangedEvent>,
    IConsumer<ResourceDeploymentReconciliationRequestedEvent>, IConsumer<ResourceDeploymentDeletionRequestedEvent>,
    IConsumer<ResourceDeploymentReconciliationStartedEvent>, IConsumer<ResourceDeploymentAppliedEvent>,
    IConsumer<ResourceDeploymentFailedEvent>, IConsumer<ResourceDeploymentDeletedEvent>
{
    public Task Consume(ConsumeContext<SeaweedFSServiceCreatedEvent> context) =>
        HandleAsync(context.Message, context.CancellationToken);

    public Task Consume(ConsumeContext<SeaweedFSServiceChangedEvent> context) =>
        HandleAsync(context.Message, context.CancellationToken);

    public Task Consume(ConsumeContext<ResourceDeploymentReconciliationRequestedEvent> context) =>
        HandleAsync(context.Message, context.CancellationToken);

    public Task Consume(ConsumeContext<ResourceDeploymentDeletionRequestedEvent> context) =>
        HandleAsync(context.Message, context.CancellationToken);

    public Task Consume(ConsumeContext<ResourceDeploymentReconciliationStartedEvent> context) =>
        HandleAsync(context.Message, context.CancellationToken);

    public Task Consume(ConsumeContext<ResourceDeploymentAppliedEvent> context) =>
        HandleAsync(context.Message, context.CancellationToken);

    public Task Consume(ConsumeContext<ResourceDeploymentFailedEvent> context) =>
        HandleAsync(context.Message, context.CancellationToken);

    public Task Consume(ConsumeContext<ResourceDeploymentDeletedEvent> context) =>
        HandleAsync(context.Message, context.CancellationToken);

    public Task HandleAsync(SeaweedFSServiceCreatedEvent message, CancellationToken ct = default) => publish(
        new RealtimeChange(
            SeaweedFSRealtime.Topic,
            message.EventCore.TenantId,
            message.SeaweedFSId,
            message.ResourceGroupId,
            message.ResourceRevision),
        ct);

    public Task HandleAsync(SeaweedFSServiceChangedEvent message, CancellationToken ct = default) => publish(
        new RealtimeChange(
            SeaweedFSRealtime.Topic,
            message.EventCore.TenantId,
            message.SeaweedFSId,
            message.ResourceGroupId,
            message.ResourceRevision),
        ct);

    public Task HandleAsync(ResourceDeploymentReconciliationRequestedEvent message, CancellationToken ct = default) =>
        NotifyDeploymentAsync(
            message.EventCore,
            message.ResourceType,
            message.ResourceId,
            message.ResourceGroupId,
            message.ResourceRevision,
            message.Generation,
            ct);

    public Task HandleAsync(ResourceDeploymentDeletionRequestedEvent message, CancellationToken ct = default) =>
        NotifyDeploymentAsync(
            message.EventCore,
            message.ResourceType,
            message.ResourceId,
            message.ResourceGroupId,
            message.ResourceRevision,
            message.Generation,
            ct);

    public Task HandleAsync(ResourceDeploymentReconciliationStartedEvent message, CancellationToken ct = default) =>
        NotifyDeploymentAsync(
            message.EventCore,
            message.ResourceType,
            message.ResourceId,
            message.ResourceGroupId,
            message.ResourceRevision,
            message.Generation,
            ct);

    public Task HandleAsync(ResourceDeploymentAppliedEvent message, CancellationToken ct = default) =>
        NotifyDeploymentAsync(
            message.EventCore,
            message.ResourceType,
            message.ResourceId,
            message.ResourceGroupId,
            message.ResourceRevision,
            message.Generation,
            ct);

    public Task HandleAsync(ResourceDeploymentFailedEvent message, CancellationToken ct = default) =>
        NotifyDeploymentAsync(
            message.EventCore,
            message.ResourceType,
            message.ResourceId,
            message.ResourceGroupId,
            message.ResourceRevision,
            message.Generation,
            ct);

    public Task HandleAsync(ResourceDeploymentDeletedEvent message, CancellationToken ct = default) =>
        NotifyDeploymentAsync(
            message.EventCore,
            message.ResourceType,
            message.ResourceId,
            message.ResourceGroupId,
            message.ResourceRevision,
            message.Generation,
            ct);

    private Task NotifyDeploymentAsync(
        EventCore core,
        string? type,
        string? resourceId,
        string? groupId,
        long revision,
        long generation,
        CancellationToken ct)
    {
        if (type is not null && type != SeaweedFSResourceDeployment.ResourceType.Value)
            return Task.CompletedTask;
        // Historical requests without a provider identity invalidate authorized SeaweedFS reads broadly.
        return publish(
            new RealtimeChange(
                SeaweedFSRealtime.Topic,
                core.TenantId,
                type is null ? null : resourceId,
                groupId,
                revision,
                generation),
            ct);
    }
}
