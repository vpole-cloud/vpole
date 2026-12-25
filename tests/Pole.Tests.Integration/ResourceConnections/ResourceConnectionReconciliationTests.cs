// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Database;
using Pole.Features.Audit.Contracts;
using Pole.Features.GitOps.Application;
using Pole.Features.ResourceConnections.Application;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Application.Jobs;
using Pole.Features.ResourceConnections.Application.Kubernetes;
using Pole.Features.ResourceConnections.Application.Reconciliation;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.ResourceConnections;

[Collection(IntegrationTestCollection.Global)]
public sealed class ResourceConnectionReconciliationTests(
    MongoReplicaSetFixture fixture
) : MongoIntegrationTestBase(fixture)
{
    private readonly FakePolicyTarget policy = new();
    private IServiceScope scope = null!;
    private ServiceProvider services = null!;

    private IMongoCollection<ResourceConnection> Connections =>
        Fixture.Database.GetCollection<ResourceConnection>("ResourceConnections");

    private IMongoCollection<ResourceConnectionCleanupTombstone> Tombstones =>
        Fixture.Database.GetCollection<ResourceConnectionCleanupTombstone>("ResourceConnectionCleanupTombstones");

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        var collection = new ServiceCollection();
        collection.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
        collection.AddSingleton(Fixture.Client);
        collection.AddSingleton(Fixture.Database);
        collection.AddSingleton(TimeProvider.System);
        collection.AddSingleton<MongoRunTransaction>();
        collection.AddSingleton<StoreOutboxWrites>(Fixture.StoreOutboxWrites);
        collection.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        collection.AddGitOpsFeature();
        collection.AddResourceConnectionsFeature();
        collection.RemoveAll<IResourceConnectionPolicyTarget>();
        collection.AddSingleton<IResourceConnectionPolicyTarget>(policy);
        services = collection.BuildServiceProvider(
            new ServiceProviderOptions
            {
                ValidateScopes = true,
            });
        scope = services.CreateScope();
    }

    public override async Task DisposeAsync()
    {
        scope.Dispose();
        await services.DisposeAsync();
        await base.DisposeAsync();
    }

    [Fact]
    public async Task FailedApply_DoesNotStopTheCleanupAndRecoveryAppliesAndReverifiesDrift()
    {
        var connection = ConnectionWithAnOldLocation();
        await Connections.InsertOneAsync(connection);
        var reconciler = scope.ServiceProvider.GetRequiredService<ResourceConnectionReconciler>();
        policy.ApplyFailureTarget = "target-2";

        await reconciler.ReconcileAsync(connection.TenantId, connection.Id, connection.Generation);

        var partial = Assert.IsType<ActiveResourceConnection>((await LoadAsync(connection.Id)).Lifecycle);
        Assert.Equal("TargetUnavailable", Assert.IsType<FailedConnectionApply>(partial.Target.Status).Reason);
        Assert.IsType<CompletedConnectionCleanup>(Assert.Single(partial.RetiringTargets).Status);

        policy.ApplyFailureTarget = null;
        await scope.ServiceProvider.GetRequiredService<ResourceConnectionRecoveryJob>().RecoverAsync();
        var applied = Assert.IsType<ActiveResourceConnection>((await LoadAsync(connection.Id)).Lifecycle);
        Assert.IsType<AppliedConnectionApply>(applied.Target.Status);
        Assert.Equal(["target-2"], policy.ApplyAttempts.Keys);
        Assert.True(policy.ApplyAttempts["target-2"] >= 2);

        policy.ApplyFailureTarget = "target-2";
        await scope.ServiceProvider.GetRequiredService<ResourceConnectionRecoveryJob>().RecoverAsync();
        var drift = Assert.IsType<ActiveResourceConnection>((await LoadAsync(connection.Id)).Lifecycle);
        Assert.Equal("TargetUnavailable", Assert.IsType<FailedConnectionApply>(drift.Target.Status).Reason);
    }

    [Fact]
    public async Task DeleteRetriesFailedLocationThenPermanentlyRetainsHiddenCleanupAuthority()
    {
        var connection = ConnectionWithAnOldLocation();
        var deleting = connection.BeginDeletion(DateTime.UtcNow);
        await Connections.InsertOneAsync(deleting);
        policy.CleanupFailureTarget = "target-1";

        await scope.ServiceProvider
            .GetRequiredService<ResourceConnectionReconciler>()
            .ReconcileAsync(deleting.TenantId, deleting.Id, deleting.Generation);

        var incomplete = await LoadAsync(connection.Id);
        var cleanup = Assert.IsType<DeletingResourceConnection>(incomplete.Lifecycle);
        Assert.IsType<CompletedConnectionCleanup>(cleanup.Targets[0].Status);
        Assert.Equal("TargetUnavailable", Assert.IsType<FailedConnectionCleanup>(cleanup.Targets[1].Status).Reason);
        Assert.Equal(0, await Tombstones.CountDocumentsAsync(item => item.Id == connection.Id));

        policy.CleanupFailureTarget = "target-2";
        await scope.ServiceProvider.GetRequiredService<ResourceConnectionRecoveryJob>().RecoverAsync();
        var rechecked = Assert.IsType<DeletingResourceConnection>((await LoadAsync(connection.Id)).Lifecycle);
        Assert.Equal("TargetUnavailable", Assert.IsType<FailedConnectionCleanup>(rechecked.Targets[0].Status).Reason);
        Assert.IsType<CompletedConnectionCleanup>(rechecked.Targets[1].Status);
        Assert.Equal(0, await Tombstones.CountDocumentsAsync(item => item.Id == connection.Id));

        policy.CleanupFailureTarget = null;
        await scope.ServiceProvider.GetRequiredService<ResourceConnectionRecoveryJob>().RecoverAsync();

        Assert.Equal(0, await Connections.CountDocumentsAsync(item => item.Id == connection.Id));
        var tombstone = await Tombstones.Find(item => item.Id == connection.Id).SingleAsync();
        Assert.Equal(connection.TenantId, tombstone.TenantId);
        Assert.Equal(2, tombstone.Targets.Count);
        Assert.Equal("source-namespace-target-2", tombstone.Targets[0].Source.Namespace);
        Assert.Equal(2, policy.TombstoneCleanupAttempts);
        await scope.ServiceProvider.GetRequiredService<ResourceConnectionRecoveryJob>().RecoverAsync();
        Assert.Equal(4, policy.TombstoneCleanupAttempts);
    }

    [Fact]
    public async Task RecoveryFailure_DowngradesCompletedRetiredLocationForDiagnosis()
    {
        var original = Connection(Target("target-1"));
        var oldSnapshot = Assert.IsType<ActiveResourceConnection>(original.Lifecycle).Target.Snapshot;
        var moved = original.RefreshResolvedTarget(
            oldSnapshot with
            {
                DestinationRuntimeCellId = "new-destination-cell",
                DestinationNamespace = "new-destination-namespace",
            });
        var completed = Assert.IsType<ConnectionCleanupRecorded>(
                moved.RecordCleanupCompleted(oldSnapshot.PolicyLocation, moved.Generation, DateTime.UtcNow).Value)
            .Connection;
        await Connections.InsertOneAsync(completed);
        policy.CleanupFailureTarget = "target-1";

        await scope.ServiceProvider.GetRequiredService<ResourceConnectionRecoveryJob>().RecoverAsync();

        var active = Assert.IsType<ActiveResourceConnection>((await LoadAsync(completed.Id)).Lifecycle);
        var failed = Assert.Single(active.RetiringTargets);
        Assert.Equal("TargetUnavailable", Assert.IsType<FailedConnectionCleanup>(failed.Status).Reason);
    }

    private Task<ResourceConnection> LoadAsync(string id) => Connections.Find(item => item.Id == id).SingleAsync();

    /// <summary>Its policy moved from "target-1" to "target-2", so both locations need work.</summary>
    private static ResourceConnection ConnectionWithAnOldLocation() =>
        Connection(Target("target-1")).RefreshResolvedTarget(Target("target-2"));

    private static ResourceConnection Connection(ConnectionTargetSnapshot target) => ResourceConnectionFactory.Create(
        ObjectId.GenerateNewId().ToString(),
        ObjectId.GenerateNewId().ToString(),
        "caller-to-cache",
        ResourceTypeId.Create("pole/web-service"),
        ObjectId.GenerateNewId().ToString(),
        "source-group",
        ResourceTypeId.Create("pole/redis"),
        ObjectId.GenerateNewId().ToString(),
        "destination-group",
        "redis",
        target);

    private static ConnectionTargetSnapshot Target(string targetId) => ConnectionTargetSnapshot.Create(
        targetId,
        $"destination-deployment-{targetId}",
        $"destination-cell-{targetId}",
        $"destination-namespace-{targetId}",
        "cache-svc",
        6379,
        6379,
        new ConnectionSourcePlacement(
            $"source-deployment-{targetId}",
            $"source-cell-{targetId}",
            $"source-namespace-{targetId}"));

    private sealed class FakePolicyTarget : IResourceConnectionPolicyTarget
    {
        public readonly Dictionary<string, int> ApplyAttempts = new();
        public string? ApplyFailureTarget;
        public string? CleanupFailureTarget;
        public int TombstoneCleanupAttempts;

        public Task<ResourceConnectionPolicyApplyOutcome> ApplyAsync(
            ResourceConnection connection,
            ConnectionTargetSnapshot snapshot,
            CancellationToken cancellationToken = default)
        {
            ApplyAttempts[snapshot.TargetId] = ApplyAttempts.GetValueOrDefault(snapshot.TargetId) + 1;
            return Task.FromResult<ResourceConnectionPolicyApplyOutcome>(
                ApplyFailureTarget == snapshot.TargetId
                    ? new ResourceConnectionPolicyTargetUnavailable()
                    : new ResourceConnectionPolicySucceeded());
        }

        public Task<ResourceConnectionPolicyDeleteOutcome> DeleteAsync(
            ResourceConnection connection,
            ConnectionTargetSnapshot snapshot,
            CancellationToken cancellationToken = default) => Task.FromResult<ResourceConnectionPolicyDeleteOutcome>(
            CleanupFailureTarget == snapshot.TargetId
                ? new ResourceConnectionPolicyTargetUnavailable()
                : new ResourceConnectionPolicySucceeded());

        public Task<ResourceConnectionPolicyDeleteOutcome> DeleteTombstoneAsync(
            ResourceConnectionCleanupTombstone tombstone,
            ConnectionTargetSnapshot snapshot,
            CancellationToken cancellationToken = default)
        {
            TombstoneCleanupAttempts++;
            return Task.FromResult<ResourceConnectionPolicyDeleteOutcome>(new ResourceConnectionPolicySucceeded());
        }
    }
}
