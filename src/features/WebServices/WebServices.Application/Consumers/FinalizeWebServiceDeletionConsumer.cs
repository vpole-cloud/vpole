// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.ResourceDeployments.Events;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Lifecycle;

namespace Pole.Features.WebServices.Application.Consumers;

public sealed class FinalizeWebServiceDeletionConsumer(
    FinalizeWebServiceDeletion finalizeWebServiceDeletion
) : IConsumer<ResourceDeploymentDeletedEvent>
{
    public Task Consume(ConsumeContext<ResourceDeploymentDeletedEvent> context)
    {
        var message = context.Message;
        if (!string.Equals(
                message.ResourceType,
                WebServiceResourceDeployment.ResourceType.Value,
                StringComparison.Ordinal))
            return Task.CompletedTask;

        return finalizeWebServiceDeletion(message.EventCore.TenantId, message.ResourceId, context.CancellationToken);
    }
}
