// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Pole.Features.ResourceConnections.Domain;
using Pole.Workloads;
using Xunit;

namespace Pole.Features.ResourceConnections.Tests;

public sealed class ResourceConnectionTests
{
    private static readonly DateTime Timestamp = new(2026, 9, 27, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Create_KeepsTheResolvedPlacementsAndImmutableReferences()
    {
        var connection = Create(Target("target-1", "destination-deployment-1"));

        var active = Assert.IsType<ActiveResourceConnection>(connection.Lifecycle);
        Assert.IsType<PendingConnectionApply>(active.Target.Status);
        Assert.Empty(active.RetiringTargets);
        var snapshot = active.Target.Snapshot;
        Assert.Equal(
            new ConnectionSourcePlacement(
                "source-deployment-target-1",
                "source-cell-target-1",
                "source-namespace-target-1"),
            snapshot.Source);
        Assert.Equal("destination-cell-target-1", snapshot.DestinationRuntimeCellId);
        Assert.Equal("destination-namespace-target-1", snapshot.DestinationNamespace);
        Assert.Equal("source-resource-id", connection.SourceResourceId);
        Assert.Equal("destination-resource-id", connection.DestinationResourceId);
        Assert.Equal("redis", connection.EndpointId);
    }

    [Fact]
    public void CreateAndRefresh_RequireResolvedPlacements()
    {
        var resolved = Target("target-1", "destination-deployment-1");
        var connection = Create(resolved);

        foreach (var incomplete in new[]
                 {
                     null!,
                     resolved with { Source = null! },
                     resolved with { Source = resolved.Source with { ResourceDeploymentId = " " } },
                     resolved with { Source = resolved.Source with { RuntimeCellId = "" } },
                     resolved with { Source = resolved.Source with { Namespace = "" } },
                     resolved with { DestinationResourceDeploymentId = "" },
                     resolved with { DestinationNamespace = " " },
                 })
        {
            Assert.ThrowsAny<ArgumentException>(() => Create(incomplete));
            Assert.ThrowsAny<ArgumentException>(() => connection.RefreshResolvedTarget(incomplete));
        }
    }

    [Fact]
    public void Refresh_FencesOlderSuccessAndFailure_WithoutChangingEndpointIdentity()
    {
        var original = Create(Target("target-1", "destination-deployment-1", port: 6379));
        var refreshed = original.RefreshResolvedTarget(Target("target-1", "destination-deployment-1", port: 6380));

        Assert.Equal("redis", refreshed.EndpointId);
        Assert.Equal(original.Generation + 1, refreshed.Generation);
        AssertApply<StaleConnectionApply>(refreshed.RecordApplied(original.Generation, Timestamp));
        AssertApply<StaleConnectionApply>(refreshed.RecordApplyFailure(original.Generation, "unavailable", Timestamp));
        var active = Assert.IsType<ActiveResourceConnection>(refreshed.Lifecycle);
        Assert.IsType<PendingConnectionApply>(active.Target.Status);
        Assert.Equal(6380, active.Target.Snapshot.DestinationPort);
        Assert.Empty(active.RetiringTargets);
    }

    [Fact]
    public void RefreshToNewPolicyLocation_RetainsOldSnapshotThroughResourcePurgeAndDeletion()
    {
        var original = Create(Target("target-1", "old-destination-deployment"));
        var moved = original.RefreshResolvedTarget(
            Target("target-1", "new-destination-deployment") with
            {
                DestinationRuntimeCellId = "new-destination-cell",
                DestinationNamespace = "new-destination-namespace",
            });
        var active = Assert.IsType<ActiveResourceConnection>(moved.Lifecycle);
        var retiring = Assert.Single(active.RetiringTargets);
        Assert.IsType<PendingConnectionCleanup>(retiring.Status);
        Assert.Equal("old-destination-deployment", retiring.Snapshot.DestinationResourceDeploymentId);
        Assert.Equal("destination-namespace-target-1", retiring.Snapshot.DestinationNamespace);
        Assert.Equal("source-deployment-target-1", retiring.Snapshot.Source.ResourceDeploymentId);
        Assert.Equal("source-cell-target-1", retiring.Snapshot.Source.RuntimeCellId);

        // Reloading without either resource aggregate models independent cleanup
        // after the resource records and their placement sets have been purged.
        var reloaded = BsonSerializer.Deserialize<ResourceConnection>(moved.ToBson());
        var deleting = reloaded.BeginDeletion(Timestamp);
        var cleanup = Assert.IsType<DeletingResourceConnection>(deleting.Lifecycle);
        Assert.Equal(2, cleanup.Targets.Count);
        Assert.Contains(
            cleanup.Targets,
            target => target.Snapshot.PolicyLocation == Location("target-1") &&
                target.Snapshot.DestinationResourceDeploymentId == "old-destination-deployment");
        Assert.Contains(
            cleanup.Targets,
            target => target.Snapshot.DestinationNamespace == "new-destination-namespace" &&
                target.Snapshot.DestinationResourceDeploymentId == "new-destination-deployment");

        var oldCleaned = AssertCleanup<ConnectionCleanupRecorded>(
                deleting.RecordCleanupCompleted(Location("target-1"), deleting.Generation, Timestamp))
            .Connection;
        Assert.False(oldCleaned.IsCleanupComplete);
        var newCleaned = AssertCleanup<ConnectionCleanupRecorded>(
                oldCleaned.RecordCleanupCompleted(
                    new ConnectionPolicyLocation("target-1", "new-destination-cell", "new-destination-namespace"),
                    oldCleaned.Generation,
                    Timestamp))
            .Connection;
        Assert.True(newCleaned.IsCleanupComplete);
    }

    [Fact]
    public void ReintroducedPolicyLocation_CancelsItsRetirementAndFencesOldCleanup()
    {
        var originalSnapshot = Target("target-1", "old-destination-deployment");
        var original = Create(originalSnapshot);
        var moved = original.RefreshResolvedTarget(
            originalSnapshot with
            {
                DestinationResourceDeploymentId = "new-destination-deployment",
                DestinationRuntimeCellId = "new-destination-cell",
                DestinationNamespace = "new-destination-namespace",
            });
        var reintroduced = moved.RefreshResolvedTarget(originalSnapshot);
        var active = Assert.IsType<ActiveResourceConnection>(reintroduced.Lifecycle);

        Assert.DoesNotContain(
            active.RetiringTargets,
            target => target.Snapshot.PolicyLocation == originalSnapshot.PolicyLocation);
        Assert.Single(active.RetiringTargets);
        AssertCleanup<StaleConnectionCleanup>(
            reintroduced.RecordCleanupCompleted(originalSnapshot.PolicyLocation, moved.Generation, Timestamp));
        AssertCleanup<CurrentConnectionPolicyLocation>(
            reintroduced.RecordCleanupCompleted(originalSnapshot.PolicyLocation, reintroduced.Generation, Timestamp));
    }

    [Fact]
    public void RetiringPolicyLocation_CanCompleteWhileConnectionRemainsActive()
    {
        var original = Create(Target("target-1", "old-destination-deployment"));
        var moved = original.RefreshResolvedTarget(
            Target("target-1", "new-destination-deployment") with
            {
                DestinationRuntimeCellId = "new-destination-cell",
                DestinationNamespace = "new-destination-namespace",
            });

        var completed = AssertCleanup<ConnectionCleanupRecorded>(
                moved.RecordCleanupCompleted(Location("target-1"), moved.Generation, Timestamp))
            .Connection;
        var active = Assert.IsType<ActiveResourceConnection>(completed.Lifecycle);
        Assert.IsType<CompletedConnectionCleanup>(active.RetiringTargets[0].Status);
        var deleting = completed.BeginDeletion(Timestamp);
        Assert.Equal(2, Assert.IsType<DeletingResourceConnection>(deleting.Lifecycle).Targets.Count);
        Assert.Contains(
            Assert.IsType<DeletingResourceConnection>(deleting.Lifecycle).Targets,
            target => target.Snapshot.PolicyLocation == Location("target-1"));
    }

    [Fact]
    public void MoveToAnotherTarget_RetainsTheOldPolicyLocationForLaterDeletion()
    {
        var moved = Create(Target("target-1", "destination-deployment-1"))
            .RefreshResolvedTarget(Target("target-2", "destination-deployment-2"));
        var active = Assert.IsType<ActiveResourceConnection>(moved.Lifecycle);
        Assert.Equal("target-2", active.Target.Snapshot.TargetId);
        Assert.Equal("target-1", Assert.Single(active.RetiringTargets).Snapshot.TargetId);

        var reloaded = BsonSerializer.Deserialize<ResourceConnection>(moved.ToBson());
        var deleting = reloaded.BeginDeletion(Timestamp);
        Assert.Equal(
            [Location("target-2"), Location("target-1")],
            Assert.IsType<DeletingResourceConnection>(deleting.Lifecycle)
                .Targets
                .Select(target => target.Snapshot.PolicyLocation));
    }

    [Fact]
    public void AppliedTarget_CannotBeDowngradedByALateFailure()
    {
        var connection = Create(Target("target-1", "destination-deployment-1"));
        var applied = AssertApply<ConnectionApplyRecorded>(connection.RecordApplied(connection.Generation, Timestamp))
            .Connection;

        AssertApply<ConnectionApplyAlreadyApplied>(
            applied.RecordApplyFailure(applied.Generation, "late failure", Timestamp));
        var active = Assert.IsType<ActiveResourceConnection>(applied.Lifecycle);
        Assert.IsType<AppliedConnectionApply>(active.Target.Status);
    }

    [Fact]
    public void Deletion_PreservesBothPlacementIdentitiesAndCannotReactivate()
    {
        var connection = Create(Target("target-1", "destination-deployment-1"));
        var deleting = connection.BeginDeletion(Timestamp);

        Assert.Equal("source-resource-id", deleting.SourceResourceId);
        Assert.Equal("destination-resource-id", deleting.DestinationResourceId);
        Assert.Equal("redis", deleting.EndpointId);
        Assert.Equal(connection.Generation + 1, deleting.Generation);
        Assert.Same(deleting, deleting.BeginDeletion(Timestamp));
        AssertApply<StaleConnectionApply>(deleting.RecordApplied(connection.Generation, Timestamp));
        AssertApply<ConnectionNoLongerActive>(deleting.RecordApplied(deleting.Generation, Timestamp));
        Assert.Throws<InvalidOperationException>(() =>
            deleting.RefreshResolvedTarget(Target("target-1", "replacement-deployment")));

        var lifecycle = Assert.IsType<DeletingResourceConnection>(deleting.Lifecycle);
        var snapshot = Assert.Single(lifecycle.Targets).Snapshot;
        Assert.Equal("source-deployment-target-1", snapshot.Source.ResourceDeploymentId);
        Assert.Equal("source-cell-target-1", snapshot.Source.RuntimeCellId);
        Assert.Equal("source-namespace-target-1", snapshot.Source.Namespace);
        Assert.Equal("destination-deployment-1", snapshot.DestinationResourceDeploymentId);
        Assert.Equal("destination-cell-target-1", snapshot.DestinationRuntimeCellId);
        Assert.Equal("destination-namespace-target-1", snapshot.DestinationNamespace);
    }

    [Fact]
    public void Cleanup_RemainsDeletingUntilEveryPolicyLocationCompletes()
    {
        var connection = Create(Target("target-1", "destination-deployment-1"))
            .RefreshResolvedTarget(Target("target-2", "destination-deployment-2"))
            .BeginDeletion(Timestamp);

        var oneComplete = AssertCleanup<ConnectionCleanupRecorded>(
                connection.RecordCleanupCompleted(Location("target-1"), connection.Generation, Timestamp))
            .Connection;
        Assert.False(oneComplete.IsCleanupComplete);
        Assert.IsType<DeletingResourceConnection>(oneComplete.Lifecycle);
        var oneFailed = AssertCleanup<ConnectionCleanupRecorded>(
                oneComplete.RecordCleanupFailure(
                    Location("target-2"),
                    oneComplete.Generation,
                    "target unavailable",
                    Timestamp))
            .Connection;
        Assert.False(oneFailed.IsCleanupComplete);
        AssertCleanup<ConnectionCleanupAlreadyCompleted>(
            oneFailed.RecordCleanupFailure(Location("target-1"), oneFailed.Generation, "late failure", Timestamp));
        var allComplete = AssertCleanup<ConnectionCleanupRecorded>(
                oneFailed.RecordCleanupCompleted(Location("target-2"), oneFailed.Generation, Timestamp))
            .Connection;
        Assert.True(allComplete.IsCleanupComplete);
        Assert.IsType<DeletingResourceConnection>(allComplete.Lifecycle);
        AssertCleanup<StaleConnectionCleanup>(
            allComplete.RecordCleanupFailure(Location("target-2"), allComplete.Generation - 1, "old", Timestamp));
    }

    [Fact]
    public void ApplyFailureIsRetryableWithinTheSameDesiredGeneration()
    {
        var connection = Create(Target("target-1", "destination-deployment-1"));
        var failed = AssertApply<ConnectionApplyRecorded>(
                connection.RecordApplyFailure(connection.Generation, "target unavailable", Timestamp))
            .Connection;
        var active = Assert.IsType<ActiveResourceConnection>(failed.Lifecycle);
        Assert.IsType<FailedConnectionApply>(active.Target.Status);

        var recovered = AssertApply<ConnectionApplyRecorded>(failed.RecordApplied(failed.Generation, Timestamp))
            .Connection;
        Assert.IsType<AppliedConnectionApply>(
            Assert.IsType<ActiveResourceConnection>(recovered.Lifecycle).Target.Status);
    }

    [Fact]
    public void MongoRoundTrip_PreservesClosedApplyAndCleanupStates()
    {
        var connection = Create(Target("target-1", "destination-deployment-1"));
        var failed = AssertApply<ConnectionApplyRecorded>(
                connection.RecordApplyFailure(connection.Generation, "target unavailable", Timestamp))
            .Connection;
        var reloadedActive = BsonSerializer.Deserialize<ResourceConnection>(failed.ToBson());
        var active = Assert.IsType<ActiveResourceConnection>(reloadedActive.Lifecycle);
        Assert.IsType<FailedConnectionApply>(active.Target.Status);

        var deleting = reloadedActive.BeginDeletion(Timestamp);
        var cleaned = AssertCleanup<ConnectionCleanupRecorded>(
                deleting.RecordCleanupCompleted(Location("target-1"), deleting.Generation, Timestamp))
            .Connection;
        var reloadedDeleting = BsonSerializer.Deserialize<ResourceConnection>(cleaned.ToBson());
        Assert.True(reloadedDeleting.IsCleanupComplete);
        var cleanup = Assert.IsType<DeletingResourceConnection>(reloadedDeleting.Lifecycle);
        Assert.IsType<CompletedConnectionCleanup>(cleanup.Targets[0].Status);
        Assert.Equal("source-namespace-target-1", cleanup.Targets[0].Snapshot.Source.Namespace);
    }

    [Fact]
    public void Suspend_closes_every_policy_and_keeps_the_identity()
    {
        var opened = AssertApply<ConnectionApplyRecorded>(
                Create(Target("target-1", "destination-deployment-1")).RecordApplied(1, Timestamp))
            .Connection
            .RefreshResolvedTarget(Target("target-2", "destination-deployment-2"));

        var connection = SuspendDestination(opened);

        Assert.Equal(
            (opened.Id, opened.Name, opened.EndpointId),
            (connection.Id, connection.Name, connection.EndpointId));
        Assert.Equal((opened.Generation + 1, opened.Revision + 1), (connection.Generation, connection.Revision));
        var suspended = Assert.IsType<SuspendedResourceConnection>(connection.Lifecycle);
        Assert.Equal((null, Until), (suspended.SourceRestorableUntilUtc, suspended.DestinationRestorableUntilUtc));
        Assert.Equal(
            [Location("target-2"), Location("target-1")],
            suspended.Targets.Select(target => target.Snapshot.PolicyLocation));
        Assert.All(suspended.Targets, target => Assert.IsType<PendingConnectionCleanup>(target.Status));
        Assert.IsType<StaleConnectionApply>(connection.RecordApplied(opened.Generation, Timestamp).Value);
    }

    [Fact]
    public void Resume_needs_both_ends()
    {
        var target = Target("target-1", "destination-deployment-1");
        var connection = SuspendDestination(SuspendSource(Create(target)));

        Assert.Throws<InvalidOperationException>(() => connection.Resume(target));
        connection = connection.RestoreEnd(Source.Type, Source.Id);
        Assert.Throws<InvalidOperationException>(() => connection.Resume(target));
        connection = connection.RestoreEnd(Destination.Type, Destination.Id);
        var resumed = connection.Resume(target);

        Assert.True(resumed.Generation > connection.Generation);
        var active = Assert.IsType<ActiveResourceConnection>(resumed.Lifecycle);
        Assert.IsType<PendingConnectionApply>(active.Target.Status);
        Assert.Empty(active.RetiringTargets);
        Assert.Throws<InvalidOperationException>(() => resumed.Resume(target));
        Assert.Throws<InvalidOperationException>(() => resumed.RestoreEnd(Source.Type, Source.Id));
    }

    [Fact]
    public void Resume_at_another_place_still_cleans_the_old_one()
    {
        var connection = SuspendSource(Create(Target("target-1", "destination-deployment-1")))
            .RestoreEnd(Source.Type, Source.Id);

        var active = Assert.IsType<ActiveResourceConnection>(
            connection.Resume(Target("target-2", "destination-deployment-2")).Lifecycle);

        Assert.Equal(Location("target-1"), Assert.Single(active.RetiringTargets).Snapshot.PolicyLocation);
    }

    [Fact]
    public void Suspend_does_not_stop_a_deletion_and_a_deletion_ends_a_suspension()
    {
        var suspended = SuspendDestination(Create(Target("target-1", "destination-deployment-1")));

        var deleting = suspended.BeginDeletion(Timestamp);

        Assert.True(deleting.Generation > suspended.Generation);
        Assert.Equal(
            Location("target-1"),
            Assert.Single(Assert.IsType<DeletingResourceConnection>(deleting.Lifecycle).Targets)
                .Snapshot.PolicyLocation);
        Assert.Same(deleting, SuspendSource(deleting));
    }

    [Fact]
    public void Suspend_rejects_a_foreign_resource_and_a_local_time()
    {
        var connection = Create(Target("target-1", "destination-deployment-1"));

        Assert.Throws<ArgumentException>(() => connection.Suspend(Source.Type, Destination.Id, Until));
        Assert.ThrowsAny<ArgumentException>(() => connection.Suspend(
            Source.Type,
            Source.Id,
            DateTime.SpecifyKind(Until, DateTimeKind.Local)));
    }

    [Fact]
    public void MongoRoundTrip_PreservesTheSuspendedState()
    {
        var connection = SuspendDestination(Create(Target("target-1", "destination-deployment-1")));
        connection = AssertCleanup<ConnectionCleanupRecorded>(
                connection.RecordCleanupCompleted(Location("target-1"), connection.Generation, Timestamp))
            .Connection;

        var reloaded = BsonSerializer.Deserialize<ResourceConnection>(connection.ToBson());

        var suspended = Assert.IsType<SuspendedResourceConnection>(reloaded.Lifecycle);
        Assert.Equal((null, Until), (suspended.SourceRestorableUntilUtc, suspended.DestinationRestorableUntilUtc));
        Assert.IsType<CompletedConnectionCleanup>(Assert.Single(suspended.Targets).Status);
        // Only a deletion ends with the removal of the connection.
        Assert.False(reloaded.IsCleanupComplete);
    }

    private static readonly DateTime Until = Timestamp.AddDays(7);

    private static readonly (ResourceTypeId Type, string Id) Source = (ResourceTypeId.Create("pole/web-service"),
        "source-resource-id");

    private static readonly (ResourceTypeId Type, string Id) Destination = (ResourceTypeId.Create("pole/redis"),
        "destination-resource-id");

    private static ResourceConnection SuspendSource(ResourceConnection connection) =>
        connection.Suspend(Source.Type, Source.Id, Until);

    private static ResourceConnection SuspendDestination(ResourceConnection connection) =>
        connection.Suspend(Destination.Type, Destination.Id, Until);

    private static T AssertApply<T>(ConnectionApplyOutcome outcome)
        where T : class => Assert.IsType<T>(outcome.Value);

    private static T AssertCleanup<T>(ConnectionCleanupOutcome outcome)
        where T : class => Assert.IsType<T>(outcome.Value);

    private static ResourceConnection Create(ConnectionTargetSnapshot target) => ResourceConnectionFactory.Create(
        ObjectId.GenerateNewId().ToString(),
        "tenant-id",
        "cache-link",
        ResourceTypeId.Create("pole/web-service"),
        "source-resource-id",
        "source-group",
        ResourceTypeId.Create("pole/redis"),
        "destination-resource-id",
        "destination-group",
        "redis",
        target);

    private static ConnectionTargetSnapshot Target(
        string targetId,
        string destinationDeploymentId,
        int port = 6379) => ConnectionTargetSnapshot.Create(
        targetId,
        destinationDeploymentId,
        $"destination-cell-{targetId}",
        $"destination-namespace-{targetId}",
        "redis-destination-service",
        6379,
        port,
        new ConnectionSourcePlacement(
            $"source-deployment-{targetId}",
            $"source-cell-{targetId}",
            $"source-namespace-{targetId}"));

    private static ConnectionPolicyLocation Location(string targetId) => new(
        targetId,
        $"destination-cell-{targetId}",
        $"destination-namespace-{targetId}");
}
