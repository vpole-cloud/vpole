// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.FSharp.Core;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Postgres.Application.Kubernetes;
using Pole.Features.Postgres.Domain;
using Pole.Features.ResourceDeployments.Application.Observation;
using Pole.Features.ResourceDeployments.Application.Reconciliation;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Observation;
using Pole.Testing.Kubernetes;
using Pole.Workloads;
using Xunit;

namespace Pole.Tests.Integration.ResourceDeployments;

public sealed partial class ResourceDeploymentObservationStoreTests
{
    [Fact]
    public async Task PreparedPostgresClusterIsNotClaimedAgainWithoutAPauseAndStartsOnceItIsConfigured()
    {
        var seeded = await SeedAsync();
        await Fixture.DbContext.ResourceDeployments.UpdateOneAsync(
            item => item.Id == seeded.Context.Deployment.Id,
            Builders<ResourceDeployment>.Update.Set(item => item.ResourceType, "pole/postgresql"));
        var identity = new ObservationIdentity(seeded.Context.Deployment.TenantId, seeded.Context.Deployment.Id);
        var lookups = 0;
        LookupDeploymentTarget lookup = (id, _) =>
        {
            Interlocked.Increment(ref lookups);
            return Task.FromResult<LookupDeploymentTargetOutcome>(
                new DeploymentTargetLookupDto(
                    id,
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
                    NetworkPolicy: DeploymentTargetNetworkPolicyDto.Unknown));
        };
        var cluster = PostgresCluster.CreatePrepared(
            identity.TenantId,
            "prepared",
            seeded.Context.Deployment.ResourceGroupId,
            17,
            ObjectId.GenerateNewId().ToString(),
            new CreatePostgresClusterOptions(
                FSharpOption<string>.Some(seeded.Context.Deployment.ResourceId),
                1,
                20,
                PostgresReplicationMode.Asynchronous),
            PostgresBootstrapCredential.Create(
                ObjectId.GenerateNewId().ToString(),
                "password",
                ObjectId.GenerateNewId().ToString()));
        var catalog = new ResourceDeploymentObserverCatalog(
        [
            ResourceDeploymentObserverDescriptor.Create<UnusedObserver, PostgresResourceDeploymentChangeSource>(
                ResourceTypeId.Create("pole/postgresql")),
        ]);
        var contexts = new ResourceDeploymentObservationContextLoader(
            new ResourceDeploymentOperationsPersistence(
                Fixture.DbContext.ResourceDeployments,
                null!,
                lookup,
                TimeProvider.System),
            catalog,
            lookup);
        using var budget = new ObservationReadBudget(TimeProvider.System);
        using var clients = new FakeKubernetesClientProvider(); // Knows no target, so every read fails.
        var started = 0;
        var source = new PostgresResourceDeploymentChangeSource(
            (
                _, _,
                _) =>
            {
                Interlocked.Increment(ref started);
                return Task.FromResult(FSharpOption<PostgresCluster>.Some(cluster));
            },
            clients,
            lookup,
            budget,
            TimeProvider.System);
        await using var services = new ServiceCollection().AddSingleton(catalog)
            .AddSingleton(source)
            .AddSingleton<UnusedObserver>()
            .AddSingleton<IObservationReadBudget>(budget)
            .AddSingleton(contexts)
            .AddSingleton<IResourceDeploymentObservationStore>(Store())
            .BuildServiceProvider();
        var context = await contexts.LoadWatchAsync(identity, CancellationToken.None);
        Assert.IsType<ObservationMutationAccepted>((await Store().PutDemandAsync(seeded.Demand, context!)).Value);
        var wakeup = new ResourceDeploymentObservationWakeup();
        using var coordinator = new ResourceDeploymentObservationCoordinator(
            services.GetRequiredService<IServiceScopeFactory>(),
            new ResourceDeploymentObservationOptions(),
            wakeup,
            new NativeWatchTestClock(), // Stands still, so only a changed context can start it again.
            NullLogger<ResourceDeploymentObservationCoordinator>.Instance);

        await coordinator.StartAsync(CancellationToken.None);
        await UntilAsync(() => Volatile.Read(ref started) > 0);
        // Each scan looks the target up once while the observation waits.
        var scanned = Volatile.Read(ref lookups);
        await UntilAsync(() => Volatile.Read(ref lookups) >= scanned + 5);
        Assert.Equal(1, started);
        Assert.Equal(0, await EventCountAsync());

        cluster = cluster.ConfigurePrepared(new PostgresDesiredCapacity(1, 20, PostgresReplicationMode.Asynchronous));
        await Fixture.DbContext.ResourceDeployments.UpdateOneAsync(
            item => item.Id == identity.DeploymentId,
            Builders<ResourceDeployment>.Update
                .Set(item => item.ResourceRevision, cluster.Revision)
                .Inc(item => item.DesiredGeneration, 1)
                .Inc(item => item.Revision, 1));
        await UntilAsync(() => Volatile.Read(ref started) == 2);
        scanned = Volatile.Read(ref lookups);
        await UntilAsync(() => Volatile.Read(ref lookups) >= scanned + 5);
        Assert.Equal(2, started);
        Assert.NotNull((await Store().LoadControlAsync(identity))!.LeaseExpiresAtUtc);
        await coordinator.StopAsync(CancellationToken.None);

        async Task UntilAsync(Func<bool> reached)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (!reached())
            {
                wakeup.Notify();
                await Task.Delay(10, deadline.Token);
            }
        }
    }

    [Fact]
    public async Task ReleaseWritesAnEventOnlyWhenItEndsCoverage()
    {
        var seeded = await SeedAsync();
        await Store().PutDemandAsync(seeded.Demand, seeded.Context);
        var uncovered = Assert.IsType<ObservationOwnership>(
            (await Store().ClaimLeaseAsync(seeded.Context, "replica-a")).Value);
        Assert.IsType<ObservationMutationAccepted>((await Store().ReleaseLeaseAsync(uncovered.Lease)).Value);
        Assert.Equal(0, await EventCountAsync());

        var covered = await StartAsync(seeded);
        Assert.Equal(1, await EventCountAsync());
        Assert.IsType<ObservationMutationAccepted>((await Store().ReleaseLeaseAsync(covered.Lease)).Value);
        Assert.Equal(2, await EventCountAsync());
    }

    private sealed class UnusedObserver : IResourceDeploymentObserver, IResourceDeploymentBoundObserver
    {
        public Task<ResourceDeploymentBoundObservation> ObserveBoundAsync(
            ResourceDeploymentObservationContext context,
            string bindingId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<WorkloadObservation> ObserveAsync(
            ResourceDeploymentReconciliationSnapshot deployment,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
