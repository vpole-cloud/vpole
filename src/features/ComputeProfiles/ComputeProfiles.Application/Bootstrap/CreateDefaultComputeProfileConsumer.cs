// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using Pole.Features.DeploymentTargets.Events;

namespace Pole.Features.ComputeProfiles.Application.Bootstrap;

/// <summary>Creates the default profile when a cluster is connected or accepts workloads, without a restart.</summary>
public sealed class CreateDefaultComputeProfileConsumer(
    BootstrapComputeProfiles bootstrap
) : IConsumer<DeploymentTargetCatalogChangedEvent>
{
    // The event also reports updates, validation and deletion. The bootstrap reads the current state itself.
    public Task Consume(ConsumeContext<DeploymentTargetCatalogChangedEvent> context) =>
        HandleAsync(context.CancellationToken);

    public Task HandleAsync(CancellationToken ct = default) => bootstrap(ct);
}

public sealed class CreateDefaultComputeProfileConsumerDefinition
    : ConsumerDefinition<CreateDefaultComputeProfileConsumer>
{
    protected override void ConfigureConsumer(
        IReceiveEndpointConfigurator endpointConfigurator,
        IConsumerConfigurator<CreateDefaultComputeProfileConsumer> consumerConfigurator,
        IRegistrationContext context) => endpointConfigurator.UseMessageRetry(retry =>
    {
        retry.Ignore<OperationCanceledException>();
        retry.Intervals(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30));
    });
}
