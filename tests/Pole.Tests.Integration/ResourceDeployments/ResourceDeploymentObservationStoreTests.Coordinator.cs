// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Events.Abstractions;
using Pole.Features.ResourceDeployments.Application.Observation;
using Pole.Features.ResourceDeployments.Application.Reconciliation;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceDeployments.Events;
using Pole.Observation;
using Pole.Workloads;
using Xunit;

namespace Pole.Tests.Integration.ResourceDeployments;

/// <summary>The coordinator, the owner and the Mongo store together; only Kubernetes is replaced.</summary>
public sealed partial class ResourceDeploymentObservationStoreTests
{
    [Fact]
    public async Task PeriodicVerificationKeepsTheSameObservationAndItsCoverage()
    {
        await using var running = await StartCoordinatorAsync();
        var before = await running.Store.LoadControlAsync(running.Identity);

        await ChangeAsync(running, current => current.RequestVerification(DateTime.UtcNow));
        await AssertStillCoveredAsync(running);
        await ChangeAsync(running, Claim);
        await AssertStillCoveredAsync(running);
        var verified = await ChangeAsync(running, Finish);
        await AssertStillCoveredAsync(running);

        var after = await running.Store.LoadControlAsync(running.Identity);
        Assert.Equal(before!.Epoch, after!.Epoch);
        Assert.Equal(before.SourceControlVersion, after.SourceControlVersion);
        Assert.Equal(1, running.Source.Started);
        Assert.Empty(running.Logs);
        // The browser ignores a change that names another revision than the one it shows.
        var events = await Fixture.DbContext.OutboxMessages.Find(item => item.EventType == EventName).ToListAsync();
        var last = events.Select(item => JsonSerializer.Deserialize<ResourceDeploymentObservationChangedEvent>(
                item.PayloadJson,
                EventExtensions.SerializerOptions)!)
            .MaxBy(item => item.ObservationVersion);
        Assert.Equal(verified.Revision, last!.DeploymentRevision);
    }

    [Theory]
    [InlineData("interest")]
    [InlineData("target-disabled")]
    [InlineData("target-deletion")]
    [InlineData("deletion")]
    [InlineData("new-generation")]
    [InlineData("purge")]
    public async Task ObservationEndsAtOnceWhenItsReasonGoesAway(string change)
    {
        await using var running = await StartCoordinatorAsync();
        switch (change)
        {
            case "interest":
                await running.Store.RemoveDemandAsync(running.Demand);
                break;
            case "target-disabled":
                await ChangeTargetAsync(running, target => target with { Enabled = false }, "Enabled", false);
                break;
            case "target-deletion":
                await ChangeTargetAsync(
                    running,
                    target => target with { DeletionRequested = true },
                    "DeletionRequestedAtUtc",
                    DateTime.UtcNow);
                break;
            case "deletion":
                await ChangeAsync(running, current => current.RequestDeletion(DateTime.UtcNow));
                break;
            case "new-generation":
                await ChangeAsync(
                    running,
                    current => current.RequestReconciliation(current.ResolvedPlacement, true, DateTime.UtcNow));
                break;
            case "purge":
                await Fixture.DbContext.ResourceDeployments.DeleteOneAsync(item =>
                    item.Id == running.Identity.DeploymentId);
                break;
        }

        // The next hint makes the owner ask the store, as a running workload does all the time.
        running.Source.Invalidate();
        await running.Source.FirstEnded.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static ResourceDeployment Claim(ResourceDeployment current) => current.Start(
        current.DesiredGeneration,
        ResourceDeploymentOperation.Apply,
        ObjectId.GenerateNewId().ToString(),
        DateTime.UtcNow,
        DateTime.UtcNow.AddMinutes(5));

    private static ResourceDeployment Finish(ResourceDeployment current) => current.Complete(
        current.DesiredGeneration,
        ResourceDeploymentOperation.Apply,
        ((ReconcilingResourceDeploymentState)current.State).ClaimId,
        [],
        DateTime.UtcNow);

    /// <summary>Waits for a sample that began after the change, and for a scan of the coordinator.</summary>
    private static async Task AssertStillCoveredAsync(RunningCoordinator running)
    {
        var version = (await running.Store.LoadControlAsync(running.Identity))!.ObservationVersion;
        running.Source.Invalidate();
        await WaitForCoverageAsync(running, version + 1);
        running.Wakeup.Notify();
        await Task.Delay(ObservationPolicy.CoordinationInterval + TimeSpan.FromMilliseconds(200));
        Assert.True((await running.Store.LoadControlAsync(running.Identity))!.SourceHealthy);
    }

    private static async Task WaitForCoverageAsync(RunningCoordinator running, long version)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var context = await running.Contexts.LoadWatchAsync(running.Identity, deadline.Token);
            if (await running.Store.LoadFreshSnapshotAsync(context!, deadline.Token) is { } snapshot &&
                snapshot.ObservationVersion >= version)
                return;
            await Task.Delay(25, deadline.Token);
        }
    }

    private async Task<ResourceDeployment> ChangeAsync(
        RunningCoordinator running,
        Func<ResourceDeployment, ResourceDeployment> change)
    {
        while (true)
        {
            var current = await Fixture.DbContext
                .ResourceDeployments
                .Find(item => item.Id == running.Identity.DeploymentId)
                .SingleAsync();
            var next = change(current);
            var replaced = await Fixture.DbContext.ResourceDeployments.ReplaceOneAsync(
                item => item.Id == current.Id && item.ReferenceFence == current.ReferenceFence,
                next);
            if (replaced.ModifiedCount == 1)
                return next;
        }
    }

    private Task ChangeTargetAsync(
        RunningCoordinator running,
        Func<DeploymentTargetLookupDto, DeploymentTargetLookupDto> change,
        string field,
        BsonValue value)
    {
        running.Target = change(running.Target);
        return Targets.UpdateOneAsync(
            new BsonDocument("_id", ObjectId.Parse(running.Target.Id)),
            Builders<BsonDocument>.Update.Set(field, value));
    }

    private async Task<RunningCoordinator> StartCoordinatorAsync()
    {
        var seeded = await SeedAsync();
        var running = new RunningCoordinator(Store(), seeded);
        await ChangeAsync(running, Claim);
        await ChangeAsync(running, Finish);
        LookupDeploymentTarget lookup = (_, _) =>
            Task.FromResult<LookupDeploymentTargetOutcome>(running.Target);
        var catalog = new ResourceDeploymentObserverCatalog(
        [
            ResourceDeploymentObserverDescriptor.Create<CoordinatorObserver, CoordinatorSource>(
                ResourceTypeId.Create("pole/web-service")),
        ]);
        running.Contexts = new ResourceDeploymentObservationContextLoader(
            new ResourceDeploymentOperationsPersistence(
                Fixture.DbContext.ResourceDeployments,
                null!,
                lookup,
                TimeProvider.System),
            catalog,
            lookup);
        await running.StartAsync(catalog);
        var context = await running.Contexts.LoadWatchAsync(running.Identity, CancellationToken.None);
        Assert.IsType<ObservationMutationAccepted>((await running.Store.PutDemandAsync(seeded.Demand, context!)).Value);
        running.Wakeup.Notify();
        await WaitForCoverageAsync(running, 1);
        return running;
    }

    private sealed class RunningCoordinator(
        IResourceDeploymentObservationStore store,
        SeededObservation seeded
    ) : ILogger<ResourceDeploymentObservationCoordinator>, IAsyncDisposable
    {
        private readonly ObservationReadBudget budget = new(TimeProvider.System);
        private ResourceDeploymentObservationCoordinator? coordinator;
        private ServiceProvider? services;

        public IResourceDeploymentObservationStore Store => store;
        public ObservationDemandIdentity Demand => seeded.Demand.Identity;
        public ObservationIdentity Identity { get; } = new(
            seeded.Context.Deployment.TenantId,
            seeded.Context.Deployment.Id);

        public ResourceDeploymentObservationWakeup Wakeup { get; } = new();
        public CoordinatorSource Source { get; } = new();
        public ConcurrentQueue<string> Logs { get; } = new();
        public ResourceDeploymentObservationContextLoader Contexts { get; set; } = null!;

        public DeploymentTargetLookupDto Target { get; set; } = new(
            seeded.Context.Deployment.Placement.DeploymentTargetId,
            "Target",
            "cluster",
            "Kubeconfig",
            1,
            new DeploymentTargetWorkloadConfigurationLookupDto(
                1,
                null,
                new DeploymentTargetNetworkSourcesDto(
                    ImmutableDictionary<string, DeploymentTargetNetworkSourceDto>.Empty),
                DeploymentTargetNetworkDestinationsDto.None),
            1,
            true,
            true,
            false,
            "Healthy",
            TechnicalName: "target",
            NetworkPolicy: DeploymentTargetNetworkPolicyDto.Unknown);

        public Task StartAsync(ResourceDeploymentObserverCatalog catalog)
        {
            services = new ServiceCollection()
                .AddSingleton(catalog)
                .AddSingleton(Source)
                .AddSingleton<CoordinatorObserver>()
                .AddSingleton<IObservationReadBudget>(budget)
                .AddSingleton(Contexts)
                .AddSingleton(store)
                .BuildServiceProvider();
            coordinator = new ResourceDeploymentObservationCoordinator(
                services.GetRequiredService<IServiceScopeFactory>(),
                new ResourceDeploymentObservationOptions(),
                Wakeup,
                TimeProvider.System,
                this);
            return coordinator.StartAsync(CancellationToken.None);
        }

        public async ValueTask DisposeAsync()
        {
            if (coordinator is not null)
            {
                await coordinator.StopAsync(CancellationToken.None);
                coordinator.Dispose();
            }

            if (services is not null)
                await services.DisposeAsync();
            budget.Dispose();
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
                Logs.Enqueue(formatter(state, exception));
        }
    }

    private sealed class CoordinatorSource : IResourceDeploymentObservationChangeSource
    {
        private readonly TaskCompletionSource firstEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Channel<bool> hints = Channel.CreateUnbounded<bool>();
        private int started;

        public int Started => Volatile.Read(ref started);
        public Task FirstEnded => firstEnded.Task;

        public async IAsyncEnumerable<ResourceDeploymentObservationChange> WatchAsync(
            ResourceDeploymentObservationContext context,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref started);
            try
            {
                yield return new ResourceDeploymentObservationChange(
                    ResourceDeploymentObservationChangeKind.SourceReady,
                    "owned-controller");
                await foreach (var _ in hints.Reader.ReadAllAsync(cancellationToken))
                    yield return new ResourceDeploymentObservationChange(
                        ResourceDeploymentObservationChangeKind.Invalidated,
                        "owned-controller");
            }
            finally
            {
                firstEnded.TrySetResult();
            }
        }

        public void Invalidate() => hints.Writer.TryWrite(true);
    }

    private sealed class CoordinatorObserver : IResourceDeploymentObserver, IResourceDeploymentBoundObserver
    {
        public Task<ResourceDeploymentBoundObservation> ObserveBoundAsync(
            ResourceDeploymentObservationContext context,
            string bindingId,
            CancellationToken cancellationToken = default) => Task.FromResult(Sample());

        public Task<WorkloadObservation> ObserveAsync(
            ResourceDeploymentReconciliationSnapshot deployment,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
