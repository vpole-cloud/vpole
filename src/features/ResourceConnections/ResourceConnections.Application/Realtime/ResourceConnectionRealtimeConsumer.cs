// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.Realtime.Contracts;
using Pole.Features.ResourceConnections.Events;

namespace Pole.Features.ResourceConnections.Application.Realtime;

/// <summary>
///     A connection belongs to its source's and its destination's groups. Each hint carries both, read from the
///     committed event, so it reaches only recipients who hold the read permission in both groups.
/// </summary>
public static class ResourceConnectionRealtime
{
    public const string Topic = "resource-connections";

    public static RealtimeChange Change(
        string tenantId,
        string connectionId,
        string sourceResourceGroupId,
        string destinationResourceGroupId,
        long? revision,
        long generation) => new(
        Topic,
        tenantId,
        connectionId,
        sourceResourceGroupId,
        revision,
        generation,
        AdditionalResourceGroupIds: sourceResourceGroupId == destinationResourceGroupId
            ? null
            : [destinationResourceGroupId]);
}

public sealed class NotifyResourceConnectionChangedConsumer(
    PublishRealtimeChange publish
) : IConsumer<ResourceConnectionCreatedEvent>, IConsumer<ResourceConnectionReconciliationRequestedEvent>,
    IConsumer<ResourceConnectionDeletionRequestedEvent>, IConsumer<ResourceConnectionChangedEvent>
{
    public Task Consume(ConsumeContext<ResourceConnectionChangedEvent> context) =>
        HandleAsync(context.Message, context.CancellationToken);

    public Task Consume(ConsumeContext<ResourceConnectionCreatedEvent> context) =>
        HandleAsync(context.Message, context.CancellationToken);

    public Task Consume(ConsumeContext<ResourceConnectionDeletionRequestedEvent> context) =>
        HandleAsync(context.Message, context.CancellationToken);

    public Task Consume(ConsumeContext<ResourceConnectionReconciliationRequestedEvent> context) =>
        HandleAsync(context.Message, context.CancellationToken);

    public Task HandleAsync(ResourceConnectionCreatedEvent message, CancellationToken ct = default) => publish(
        ResourceConnectionRealtime.Change(
            message.EventCore.TenantId,
            message.ConnectionId,
            message.SourceResourceGroupId,
            message.DestinationResourceGroupId,
            null,
            message.Generation),
        ct);

    public Task HandleAsync(ResourceConnectionReconciliationRequestedEvent message, CancellationToken ct = default) =>
        publish(
            ResourceConnectionRealtime.Change(
                message.EventCore.TenantId,
                message.ConnectionId,
                message.SourceResourceGroupId,
                message.DestinationResourceGroupId,
                null,
                message.Generation),
            ct);

    public Task HandleAsync(ResourceConnectionDeletionRequestedEvent message, CancellationToken ct = default) =>
        publish(
            ResourceConnectionRealtime.Change(
                message.EventCore.TenantId,
                message.ConnectionId,
                message.SourceResourceGroupId,
                message.DestinationResourceGroupId,
                null,
                message.Generation),
            ct);

    public Task HandleAsync(ResourceConnectionChangedEvent message, CancellationToken ct = default) => publish(
        ResourceConnectionRealtime.Change(
            message.EventCore.TenantId,
            message.ConnectionId,
            message.SourceResourceGroupId,
            message.DestinationResourceGroupId,
            message.Revision,
            message.Generation),
        ct);
}
