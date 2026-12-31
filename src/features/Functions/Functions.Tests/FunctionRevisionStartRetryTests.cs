// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MassTransit;
using MassTransit.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pole.Features.Events.Abstractions;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.FunctionApps;
using Pole.Features.Functions.Application.Lifecycle;
using Pole.Features.Functions.Application.Runtime.Provisioning;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Events;
using Pole.Features.Functions.Runtime.Consumers;
using Pole.Features.Functions.Runtime.Kubernetes;
using Pole.Features.Functions.Runtime.Provisioning;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Functions.Protocol;
using Xunit;

namespace Pole.Features.Functions.Tests;

/// <summary>Handles the created event on an in-memory bus with a Kubernetes API that fails.</summary>
public sealed class FunctionRevisionStartRetryTests
{
    [Fact]
    public async Task Registered_consumer_repeats_a_start_after_a_temporary_error()
    {
        var start = new RevisionStart(attempt => attempt == 1 ? Unavailable() : Completed());
        // The production registration with its real first delay of two seconds.
        await using var provider = start.CreateBus(bus =>
            bus.AddConsumers(typeof(FunctionRevisionCreatedConsumer).Assembly));

        await start.SendAsync(provider);

        await start.Provisioned.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(2, start.Attempts);
        Assert.Empty(start.StoredChecks);
    }

    [Fact]
    public async Task Exhausted_retries_store_one_failed_check_and_no_error_message()
    {
        var start = new RevisionStart(_ => Unavailable());
        await using var provider = start.CreateBus(bus =>
            bus.AddConsumer<FunctionRevisionCreatedConsumer, FastRetries>());

        await start.SendAsync(provider);

        var harness = provider.GetRequiredService<ITestHarness>();
        Assert.True(await harness.Consumed.Any<FunctionRevisionCreatedEvent>(message => message.Exception is null));
        Assert.Equal(4, start.Attempts);
        Assert.Equal(
            [new FunctionRevisionFailure("kubernetes-apply", "Kubernetes answered HTTP 503.", Reason: null)],
            start.StoredChecks);
        Assert.Empty(harness.Published.Select<Fault<FunctionRevisionCreatedEvent>>());
    }

    [Fact]
    public async Task Other_exceptions_go_to_the_error_queue_at_once()
    {
        var start = new RevisionStart(_ => throw new InvalidOperationException("Bug."));
        await using var provider = start.CreateBus(bus =>
            bus.AddConsumer<FunctionRevisionCreatedConsumer, FastRetries>());

        await start.SendAsync(provider);

        var harness = provider.GetRequiredService<ITestHarness>();
        Assert.True(await harness.Published.Any<Fault<FunctionRevisionCreatedEvent>>());
        Assert.Equal(1, start.Attempts);
        Assert.Empty(start.StoredChecks);
    }

    private static FunctionRevisionKubernetesMutationOutcome Unavailable() =>
        new FunctionRevisionKubernetesOperationError(
            new FunctionRevisionKubernetesUnavailable("Kubernetes answered HTTP 503."));

    private static FunctionRevisionKubernetesMutationOutcome Completed() =>
        new FunctionRevisionKubernetesMutationCompleted();

    private sealed class FastRetries : ConsumerDefinition<FunctionRevisionCreatedConsumer>
    {
        protected override void ConfigureConsumer(
            IReceiveEndpointConfigurator endpointConfigurator,
            IConsumerConfigurator<FunctionRevisionCreatedConsumer> consumerConfigurator,
            IRegistrationContext context) => FunctionRevisionCreatedConsumerDefinition.Retry(
            endpointConfigurator,
            [TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1)]);
    }

    private sealed class RevisionStart(
        Func<int, FunctionRevisionKubernetesMutationOutcome> apply
    ) : IFunctionRevisionKubernetesManager, IFunctionRevisionProvisioner, IFunctionResourcePlacementResolver
    {
        private readonly TaskCompletionSource provisioned = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly FunctionAppFactory.CreateResult created = CreateApp();
        private int attempts;

        public int Attempts => Volatile.Read(ref attempts);
        public List<FunctionRevisionFailure> StoredChecks { get; } = [];
        public Task Provisioned => provisioned.Task;

        public ServiceProvider CreateBus(Action<IBusRegistrationConfigurator> addConsumer)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<LoadFunctionRevisionProvisioningSubject>((
                _, _,
                _, _) => Task.FromResult<FunctionRevisionProvisioningSubject?>(
                new FunctionRevisionProvisioningSubject(created.FunctionApp, created.Revision)));
            services.AddSingleton<LoadFunctionAppById>((
                _, _,
                _) => throw new NotSupportedException());
            services.AddSingleton<LoadExactResourceDeploymentRuntimePlacement>((_, _) =>
                throw new NotSupportedException());
            services.AddSingleton<FailFunctionRevision>((
                _, _,
                _, _,
                _, _) => throw new NotSupportedException());
            services.AddSingleton<RecordFunctionRevisionStartFailure>((
                _, failure,
                _) =>
            {
                StoredChecks.Add(failure);
                return Task.FromResult<RecordFunctionRevisionStartFailureOutcome>(new FunctionRevisionStartDeferred());
            });
            services.AddSingleton<IFunctionResourcePlacementResolver>(this);
            services.AddSingleton<IFunctionRevisionKubernetesManager>(this);
            services.AddSingleton<IFunctionRevisionProvisioner>(this);
            services.AddMassTransitTestHarness(addConsumer);
            return services.BuildServiceProvider();
        }

        public async Task SendAsync(ServiceProvider provider)
        {
            var harness = provider.GetRequiredService<ITestHarness>();
            await harness.Start();
            var app = created.FunctionApp;
            // The in-memory transport does not route the versioned event name, so the message goes to the endpoint.
            var endpoint = await harness.GetConsumerEndpoint<FunctionRevisionCreatedConsumer>();
            await endpoint.Send(
                new FunctionRevisionCreatedEvent(
                    app.Id,
                    created.Revision.Id,
                    created.Revision.RevisionNumber,
                    new FunctionPlacementSnapshot(
                        app.Placement.ResourceDeploymentId,
                        app.Placement.RuntimeCellId,
                        app.Placement.DeploymentTargetId),
                    null!)
                {
                    EventCore = EventCore.Create(app.TenantId),
                });
        }

        public Task<FunctionRevisionKubernetesMutationOutcome> ApplyAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(apply(Interlocked.Increment(ref attempts)));

        public Task<FunctionRevisionProvisioningOutcome> ProvisionAsync(
            FunctionRevisionInKubernetes subject,
            CancellationToken cancellationToken)
        {
            provisioned.TrySetResult();
            return Task.FromResult<FunctionRevisionProvisioningOutcome>(new FunctionRevisionProvisioningCompleted());
        }

        public Task<FunctionResourcePlacementOutcome> ResolveForStartAsync(
            FunctionApp app,
            CancellationToken cancellationToken = default) => ResolveForServingAsync(app, cancellationToken);

        public Task<FunctionResourcePlacementOutcome> ResolveForStopAsync(
            FunctionApp app,
            CancellationToken cancellationToken = default) => ResolveForServingAsync(app, cancellationToken);

        public Task<FunctionResourcePlacementOutcome> ResolveForServingAsync(
            FunctionApp app,
            CancellationToken cancellationToken = default) => Task.FromResult<FunctionResourcePlacementOutcome>(
            new FunctionResourcePlacement(
                app.Placement.ResourceDeploymentId,
                app.Placement.RuntimeCellId,
                app.Placement.DeploymentTargetId,
                "functions",
                "507f1f77bcf86cd799439044",
                DeploymentPlacements.Compute));

        public Task<string?> ReadStartProblemAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

        public Task<FunctionRevisionKubernetesMutationOutcome> UpdateNetworkPolicyWaitAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<FunctionRevisionKubernetesMutationOutcome> DeleteAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<FunctionRevisionKubernetesMutationOutcome> ScaleProvisioningAsync(
            FunctionRevisionInKubernetes revision,
            int replicas,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<FunctionRevisionKubernetesMutationOutcome> ScaleAsync(
            FunctionRevisionInKubernetes revision,
            int replicas,
            long coordinationGeneration,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<FunctionReplicaStateOutcome> ReadReplicaStateAsync(
            FunctionRevisionInKubernetes revision,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        private static FunctionAppFactory.CreateResult CreateApp() => FunctionAppFactory.Create(
            "tenant-1",
            "resource-group-1",
            new FunctionPlacementIdentity(
                "507f1f77bcf86cd799439091",
                "507f1f77bcf86cd799439092",
                "507f1f77bcf86cd799439093"),
            "order-functions",
            "orders",
            new FunctionRevisionSpecInput(
                new FunctionImage("registry.example", "team/functions", "v1", null, null),
                PoleFunctionProtocol.Version,
                new FunctionConfiguration(
                    ImmutableDictionary<string, string>.Empty,
                    ImmutableDictionary<string, FunctionSecretReference>.Empty),
                new FunctionResources(new FunctionResourceValues(100, 128), new FunctionResourceValues(500, 512)),
                new FunctionScalingPolicy(0, 5, 4, 8, 60, 30),
                [
                    new FunctionHandlerSpec(
                        "webhook",
                        4,
                        new HttpFunctionTriggerSpec("", "orders", ["POST"], FunctionExposure.Public)),
                ],
                InternetAccess: false),
            [],
            DateTimeOffset.UnixEpoch);
    }
}
