// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.Realtime.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.SourceBuilds.Events;
using Pole.Workloads;

namespace Pole.Features.SourceBuilds.Application.Realtime;

/// <summary>
///     Build hints are addressed by the WebService a build belongs to and delivered within that WebService's group.
///     Builds do not store the group yet (#139); its immutable group comes from the WebService's inventory
///     registration, never from a client. A removed WebService has no group, so only readers of every group receive it.
/// </summary>
public static class SourceBuildRealtime
{
    public const string Topic = "source-builds";

    /// <summary>The stable named type of a build's WebService, whose locator authorizes per-WebService subscriptions.</summary>
    public const string WebServiceType = "pole/web-service";

    public static async Task PublishAsync(
        PublishRealtimeChange publish,
        LoadRegisteredResource loadResource,
        string tenantId,
        string webServiceId,
        CancellationToken cancellationToken)
    {
        var owner = await loadResource(
            new LoadRegisteredResourceRequest(tenantId, ResourceTypeId.Create(WebServiceType), webServiceId),
            cancellationToken);
        await publish(new RealtimeChange(Topic, tenantId, webServiceId, owner?.ResourceGroupId), cancellationToken);
    }
}

public sealed class NotifySourceBuildStateChangedConsumer(
    PublishRealtimeChange publish,
    LoadRegisteredResource loadResource
) : IConsumer<SourceBuildJobStateChangedEvent>
{
    public Task Consume(ConsumeContext<SourceBuildJobStateChangedEvent> context) =>
        HandleAsync(context.Message, context.CancellationToken);

    public Task HandleAsync(SourceBuildJobStateChangedEvent message, CancellationToken cancellationToken = default) =>
        SourceBuildRealtime.PublishAsync(
            publish,
            loadResource,
            message.EventCore.TenantId,
            message.WebServiceId,
            cancellationToken);
}
