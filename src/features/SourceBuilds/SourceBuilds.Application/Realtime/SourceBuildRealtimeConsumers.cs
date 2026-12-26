// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.Realtime.Contracts;
using Pole.Features.SourceBuilds.Application.Common;
using Pole.Features.SourceBuilds.Events;

namespace Pole.Features.SourceBuilds.Application.Realtime;

/// <summary>
///     Build hints are addressed by the WebService a build belongs to and delivered within the group that the
///     configuration or job stored when it was created, carried by its committed event, never by a client. The group
///     outlives the WebService, so a removed WebService's builds reach the same readers as before.
/// </summary>
public static class SourceBuildRealtime
{
    public const string Topic = "source-builds";

    /// <summary>The stable named type of a build's WebService, whose locator authorizes per-WebService subscriptions.</summary>
    public const string WebServiceType = SourceBuildFeature.WebServiceType;

    public static Task PublishAsync(
        PublishRealtimeChange publish,
        string tenantId,
        string webServiceId,
        string resourceGroupId,
        CancellationToken cancellationToken) => publish(
        new RealtimeChange(Topic, tenantId, webServiceId, resourceGroupId),
        cancellationToken);
}

public sealed class NotifySourceBuildStateChangedConsumer(
    PublishRealtimeChange publish
) : IConsumer<SourceBuildJobStateChangedEvent>
{
    public Task Consume(ConsumeContext<SourceBuildJobStateChangedEvent> context) =>
        HandleAsync(context.Message, context.CancellationToken);

    public Task HandleAsync(SourceBuildJobStateChangedEvent message, CancellationToken cancellationToken = default) =>
        SourceBuildRealtime.PublishAsync(
            publish,
            message.EventCore.TenantId,
            message.WebServiceId,
            message.ResourceGroupId,
            cancellationToken);
}
