// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.SourceBuilds.Contracts;
using Pole.Features.WebServices.Domain;
using Pole.Features.WebServices.Events;

namespace Pole.Features.WebServices.Application.Consumers;

/// <summary>
///     Adapts the WebServices-owned events that end a release to the
///     SourceBuilds-owned completion contribution. Keeping the event contracts and
///     their payloads unchanged preserves pending outbox messages and consumers.
/// </summary>
public sealed class CompleteSourceBuildOnDeploymentConsumer(
    CompleteSourceBuildJobOnDeployment completeSourceBuildJobOnDeployment,
    TimeProvider timeProvider
) : IConsumer<WebServiceDeploymentCompletedEvent>, IConsumer<WebServiceReleaseSupersededEvent>
{
    public Task Consume(ConsumeContext<WebServiceDeploymentCompletedEvent> context) =>
        HandleAsync(context.Message, context.CancellationToken);

    public Task Consume(ConsumeContext<WebServiceReleaseSupersededEvent> context) =>
        HandleAsync(context.Message, context.CancellationToken);

    public Task HandleAsync(
        WebServiceDeploymentCompletedEvent deployment,
        CancellationToken cancellationToken = default) =>
        completeSourceBuildJobOnDeployment(
            new SourceBuildDeploymentCompletion(
                deployment.EventCore.TenantId,
                deployment.ReleaseId,
                deployment.ReleaseOutcome == nameof(WebServiceReleaseOutcome.Succeeded)
                    ? SourceBuildReleaseOutcome.Succeeded
                    : SourceBuildReleaseOutcome.Failed,
                deployment.FailureMessage,
                timeProvider.GetUtcNow().UtcDateTime),
            cancellationToken);

    public Task HandleAsync(
        WebServiceReleaseSupersededEvent superseded,
        CancellationToken cancellationToken = default) =>
        completeSourceBuildJobOnDeployment(
            new SourceBuildDeploymentCompletion(
                superseded.EventCore.TenantId,
                superseded.ReleaseId,
                SourceBuildReleaseOutcome.Superseded,
                FailureMessage: null,
                timeProvider.GetUtcNow().UtcDateTime),
            cancellationToken);
}

/// <summary>
///     A release reports its end once, so a short database error must not lose it: the build job would stay in
///     <c>Deploying</c>.
/// </summary>
public sealed class CompleteSourceBuildOnDeploymentConsumerDefinition
    : ConsumerDefinition<CompleteSourceBuildOnDeploymentConsumer>
{
    protected override void ConfigureConsumer(
        IReceiveEndpointConfigurator endpointConfigurator,
        IConsumerConfigurator<CompleteSourceBuildOnDeploymentConsumer> consumerConfigurator,
        IRegistrationContext context) => endpointConfigurator.UseMessageRetry(retry =>
        retry.Intervals(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)));
}
