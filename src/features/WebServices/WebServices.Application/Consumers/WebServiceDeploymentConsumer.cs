// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Events;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Deployments;

namespace Pole.Features.WebServices.Application.Consumers;

public sealed class WebServiceDeploymentConsumer(
    CompleteWebServiceDeployment completeWebServiceDeployment,
    TimeProvider timeProvider
) : IConsumer<ResourceDeploymentAppliedEvent>, IConsumer<ResourceDeploymentFailedEvent>
{
    public Task Consume(ConsumeContext<ResourceDeploymentAppliedEvent> context) =>
        Handle(context.Message, context.CancellationToken);

    public Task Consume(ConsumeContext<ResourceDeploymentFailedEvent> context) =>
        Handle(context.Message, context.CancellationToken);

    public Task Handle(ResourceDeploymentAppliedEvent deploymentEvent, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(
                deploymentEvent.ResourceType,
                WebServiceResourceDeployment.ResourceType.Value,
                StringComparison.Ordinal))
            return Task.CompletedTask;

        return completeWebServiceDeployment(
            deploymentEvent.EventCore.TenantId,
            deploymentEvent.ResourceId,
            new WebServiceDeploymentCompletion(
                deploymentEvent.ResourceDeploymentId,
                deploymentEvent.ResourceGroupId,
                deploymentEvent.ResourceRevision,
                deploymentEvent.Generation,
                Succeeded: true,
                CompletedAtUtc: timeProvider.GetUtcNow().UtcDateTime,
                FailureCode: null,
                FailureMessage: null,
                EventCore: deploymentEvent.EventCore),
            cancellationToken);
    }

    public Task Handle(ResourceDeploymentFailedEvent deploymentEvent, CancellationToken cancellationToken = default)
    {
        if (deploymentEvent.Retryable || !string.Equals(
                deploymentEvent.ResourceType,
                WebServiceResourceDeployment.ResourceType.Value,
                StringComparison.Ordinal) || !string.Equals(
                deploymentEvent.Operation,
                nameof(ResourceDeploymentDesiredOperation.Apply),
                StringComparison.Ordinal))
            return Task.CompletedTask;

        var failureMessage = $"Deployment failed ({deploymentEvent.FailureCode}).";
        return completeWebServiceDeployment(
            deploymentEvent.EventCore.TenantId,
            deploymentEvent.ResourceId,
            new WebServiceDeploymentCompletion(
                deploymentEvent.ResourceDeploymentId,
                deploymentEvent.ResourceGroupId,
                deploymentEvent.ResourceRevision,
                deploymentEvent.Generation,
                Succeeded: false,
                CompletedAtUtc: timeProvider.GetUtcNow().UtcDateTime,
                FailureCode: deploymentEvent.FailureCode,
                FailureMessage: failureMessage,
                EventCore: deploymentEvent.EventCore),
            cancellationToken);
    }
}
