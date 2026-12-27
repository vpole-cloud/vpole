// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MassTransit;
using MassTransit.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pole.Features.ComputeProfiles.Application.Bootstrap;
using Pole.Features.DeploymentTargets.Events;
using Pole.Platform.Hosting;
using Xunit;

namespace Pole.Tests.Integration.ComputeProfiles;

/// <summary>
///     Registers consumers from the assemblies of the production host. Without the registration the server would
///     start, but a cluster connected through the API would never get its default compute profile.
/// </summary>
public sealed class CreateDefaultComputeProfileConsumerRegistrationTests
{
    [Fact]
    public async Task The_host_delivers_a_change_of_the_cluster_and_repeats_a_failed_attempt()
    {
        var attempts = 0;
        var repeated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<BootstrapComputeProfiles>(_ =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                throw new TimeoutException("The database did not answer.");
            repeated.TrySetResult();
            return Task.CompletedTask;
        });
        services.AddMassTransitTestHarness(bus => bus.AddConsumers(PolePlatform.ApplicationAssemblies));
        await using var provider = services.BuildServiceProvider();
        var harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();

        // The in-memory transport does not route the versioned event name, so the message goes to the endpoint.
        var endpoint = await harness.GetConsumerEndpoint<CreateDefaultComputeProfileConsumer>();
        await endpoint.Send(new DeploymentTargetCatalogChangedEvent("target", Revision: 1));

        await repeated.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(2, attempts);
    }
}
