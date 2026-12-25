// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using MassTransit;
using MassTransit.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pole.Features.Events.Abstractions;
using Pole.Features.SourceBuilds.Contracts;
using Pole.Features.WebServices.Application.Consumers;
using Pole.Features.WebServices.Events;
using Xunit;

namespace Pole.Features.WebServices.Tests;

/// <summary>Handles the events that end a release on an in-memory bus with a database that fails once.</summary>
public sealed class CompleteSourceBuildOnDeploymentRetryTests
{
    [Fact]
    public async Task Registered_consumer_repeats_a_superseded_release() => await AssertRepeatedAsync(
        new WebServiceReleaseSupersededEvent("release-1", "service-1", "release-2", EventCore.Create("tenant-1")),
        SourceBuildReleaseOutcome.Superseded);

    [Theory]
    [InlineData("Succeeded", SourceBuildReleaseOutcome.Succeeded)]
    [InlineData("Failed", SourceBuildReleaseOutcome.Failed)]
    [InlineData("Unknown", SourceBuildReleaseOutcome.Failed)]
    public async Task Registered_consumer_repeats_a_completed_release(
        string releaseOutcome,
        SourceBuildReleaseOutcome expected) => await AssertRepeatedAsync(
        new WebServiceDeploymentCompletedEvent(
            "release-1",
            "service-1",
            ResourceGroupId: null,
            "deployment-1",
            ResourceRevision: 2,
            DeploymentGeneration: 3,
            Succeeded: releaseOutcome == "Succeeded",
            FailureCode: null,
            FailureMessage: null,
            releaseOutcome)
        {
            EventCore = EventCore.Create("tenant-1"),
        },
        expected);

    private static async Task AssertRepeatedAsync<TEvent>(TEvent message, SourceBuildReleaseOutcome expected)
        where TEvent : class
    {
        var received = new ConcurrentQueue<SourceBuildDeploymentCompletion>();
        var repeated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<CompleteSourceBuildJobOnDeployment>((completion, _) =>
        {
            received.Enqueue(completion);
            if (received.Count == 1)
                throw new TimeoutException("The database did not answer.");
            repeated.TrySetResult();
            return Task.CompletedTask;
        });
        // The production definition with its real first delay of two seconds.
        services.AddMassTransitTestHarness(bus =>
            bus.AddConsumer<CompleteSourceBuildOnDeploymentConsumer,
                CompleteSourceBuildOnDeploymentConsumerDefinition>());
        await using var provider = services.BuildServiceProvider();
        var harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();

        // The in-memory transport does not route the versioned event name, so the message goes to the endpoint.
        var endpoint = await harness.GetConsumerEndpoint<CompleteSourceBuildOnDeploymentConsumer>();
        await endpoint.Send(message);

        await repeated.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(2, received.Count);
        Assert.All(
            received,
            completion => Assert.Equal(
                ("tenant-1", "release-1", expected),
                (completion.TenantId, completion.ReleaseId, completion.ReleaseOutcome)));
    }
}
