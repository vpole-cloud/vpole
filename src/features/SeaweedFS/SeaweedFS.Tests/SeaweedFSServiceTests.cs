// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.ASP.Helpers;
using System.Collections.Immutable;
using MongoDB.Bson;
using Pole.Features.SeaweedFS.Domain;
using Xunit;
using Pole.Features.SeaweedFS.Application.Commands;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Endpoints.Buckets;

namespace Pole.Features.SeaweedFS.Tests;

public sealed class SeaweedFSServiceTests
{
    private static readonly CurrentUser TestUser = new("user", null);

    [Theory]
    [InlineData("app.assets", true)]
    [InlineData("123", true)]
    [InlineData("filemeta", false)]
    [InlineData("app..assets", false)]
    [InlineData("999.0.0.1", false)]
    [InlineData("xn--name", false)]
    [InlineData("test-s3alias", false)]
    public void Managed_bucket_names_match_the_operator_and_filer(string name, bool accepted)
    {
        var id = ObjectId.GenerateNewId().ToString();
        var result = new CreateSeaweedFSBucketValidator().Validate(
            new CreateSeaweedFSBucketRequest(id, new(name), id, TestUser));
        Assert.Equal(accepted, result.IsValid);
    }

    [Fact]
    public void Deletion_persists_the_original_deadline_and_is_idempotent()
    {
        var service = SeaweedFSFactory.Create(
            ObjectId.GenerateNewId().ToString(),
            "test",
            ObjectId.GenerateNewId().ToString(),
            new(
                SeaweedFSMode.SingleNode,
                new(10, ObjectId.GenerateNewId().ToString()),
                new EmbeddedSeaweedFSMetadata()),
            ImmutableHashSet<string>.Empty,
            ObjectId.GenerateNewId().ToString(),
            new(100, 128, 4, 12));
        var now = new DateTime(2026, 11, 14, 0, 0, 0, DateTimeKind.Utc);
        var deleting = service.BeginDeletion(now, TimeSpan.FromHours(6));
        Assert.Equal(
            now.AddHours(6),
            Assert.IsType<DeletingSeaweedFSLifecycle>(deleting.Lifecycle).DeletionDeadlineUtc);
        Assert.Same(deleting, deleting.BeginDeletion(now.AddHours(1), TimeSpan.Zero));
        Assert.Equal(2, deleting.Revision);
    }

    [Theory]
    [InlineData(SeaweedFSMode.SingleNode, false, 4, 12)]
    [InlineData(SeaweedFSMode.Replicated, false, 15, 36)]
    [InlineData(SeaweedFSMode.Replicated, true, 12, 33)]
    public void Quota_counts_every_physical_pod_and_pvc(
        SeaweedFSMode mode,
        bool existing,
        long pods,
        long diskGb)
    {
        var totals = SeaweedFSTopology.Calculate(mode, 250, 512, 10, existing);
        Assert.Equal(pods, totals.WorkloadInstances);
        Assert.Equal(pods * 250, totals.CpuMillis);
        Assert.Equal(pods * 512, totals.MemoryMi);
        Assert.Equal(diskGb, totals.StorageGb);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("a-tag-that-is-longer-than-thirty-chars")]
    public void Create_and_update_validation_reject_invalid_tags(string? tag)
    {
        var id = ObjectId.GenerateNewId().ToString();
        var tags = ImmutableHashSet.Create<string>(tag!);
        var create = new CreateSeaweedFS(
            id,
            "test",
            "apps",
            SeaweedFSMode.SingleNode,
            new SeaweedFSStorageSpec(10, "standard"),
            tags);
        var change = new ConfigureSeaweedFS(id, "test", tags);

        Assert.False(new CreateSeaweedFSValidator().Validate(create).IsValid);
        Assert.False(new ConfigureSeaweedFSValidator().Validate(change).IsValid);
    }

    [Fact]
    public void Restore_is_available_only_before_the_stored_deadline()
    {
        var now = new DateTime(2026, 11, 14, 0, 0, 0, DateTimeKind.Utc);
        var deleting = NewService().BeginDeletion(now, TimeSpan.FromHours(6));

        var restored = deleting.Restore(now.AddHours(5));

        Assert.IsType<ActiveSeaweedFSLifecycle>(restored.Lifecycle);
        Assert.Equal(deleting.Revision + 1, restored.Revision);
        Assert.False(deleting.Lifecycle.IsRestorable(now.AddHours(6)));
        Assert.Throws<InvalidOperationException>(() => deleting.Restore(now.AddHours(6)));
    }

    [Fact]
    public void Purge_keeps_a_deleted_bucket_deadline_and_active_buckets_inherit_the_instance_purge()
    {
        var now = new DateTime(2026, 11, 14, 0, 0, 0, DateTimeKind.Utc);
        var service = NewService();
        var instancePurge = Assert.IsType<PurgingSeaweedFSLifecycle>(
            service.BeginDeletion(now, TimeSpan.FromHours(6)).BeginPurge().Lifecycle);
        var bucket = SeaweedFSBucket.Create(
            service.TenantId,
            service.Id,
            "assets",
            ObjectId.GenerateNewId().ToString());
        var deletedBucket = bucket.BeginDeletion(now.AddHours(-1), TimeSpan.FromHours(2));

        var inherited = bucket.BeginPurge(instancePurge);
        var own = deletedBucket.BeginPurge(instancePurge);

        Assert.Same(instancePurge, inherited.Lifecycle);
        Assert.Equal(now.AddHours(1), Assert.IsType<PurgingSeaweedFSLifecycle>(own.Lifecycle).DeletionDeadlineUtc);
        Assert.Throws<InvalidOperationException>(() => bucket.BeginPurge());
    }

    [Fact]
    public void An_erasure_moves_only_the_deadline_and_only_while_a_restore_is_possible()
    {
        var now = new DateTime(2026, 11, 14, 0, 0, 0, DateTimeKind.Utc);
        var service = NewService();
        var bucket = SeaweedFSBucket.Create(
            service.TenantId,
            service.Id,
            "assets",
            ObjectId.GenerateNewId().ToString());
        var (deleting, deletingBucket) = (service.BeginDeletion(now, TimeSpan.FromHours(6)),
            bucket.BeginDeletion(now, TimeSpan.FromHours(6)));
        var later = now.AddHours(1);

        var (erased, erasedBucket) = (deleting.EraseNow(later), deletingBucket.EraseNow(later));

        var expected = new DeletingSeaweedFSLifecycle(now, later);
        Assert.Equal((expected, deleting.Revision + 1), (erased.Lifecycle, erased.Revision));
        Assert.Equal((expected, deletingBucket.Revision + 1), (erasedBucket.Lifecycle, erasedBucket.Revision));
        Assert.True(erased.ReservesName && erasedBucket.ReservesName);
        Assert.False(erased.Lifecycle.IsRestorable(later));
        Assert.True(erased.Lifecycle.IsBeingErased(later));
        Assert.True(erased.BeginPurge().Lifecycle.IsBeingErased(later));
        Assert.False(deleting.Lifecycle.IsBeingErased(later));
        Assert.False(service.Lifecycle.IsBeingErased(later));
        Assert.False(erased.BeginPurge().Tombstone(later).Lifecycle.IsBeingErased(later));

        Assert.Throws<InvalidOperationException>(() => service.EraseNow(later));
        Assert.Throws<InvalidOperationException>(() => erased.EraseNow(later));
        Assert.Throws<InvalidOperationException>(() => erased.BeginPurge().EraseNow(later));
        Assert.Throws<InvalidOperationException>(() => bucket.EraseNow(later));
    }

    [Fact]
    public void Tombstones_release_the_name_only_after_purge()
    {
        var now = new DateTime(2026, 11, 14, 0, 0, 0, DateTimeKind.Utc);
        var service = NewService();
        Assert.Throws<InvalidOperationException>(() => service.Tombstone(now));

        var tombstone = service.BeginDeletion(now, TimeSpan.Zero).BeginPurge().Tombstone(now);

        Assert.IsType<DeletedSeaweedFSLifecycle>(tombstone.Lifecycle);
        Assert.False(tombstone.ReservesName);
    }

    [Fact]
    public void Tags_and_credentials_change_only_while_active()
    {
        var now = new DateTime(2026, 11, 14, 0, 0, 0, DateTimeKind.Utc);
        var service = NewService();
        var bucket = SeaweedFSBucket.Create(
            service.TenantId,
            service.Id,
            "assets",
            ObjectId.GenerateNewId().ToString());

        Assert.Equal(2, bucket.RotateCredentials().Revision);
        Assert.Equal(["blue"], service.ActivatePrepared(["blue"]).Tags);
        Assert.Throws<InvalidOperationException>(() =>
            service.BeginDeletion(now, TimeSpan.FromHours(1)).ActivatePrepared(["blue"]));
        Assert.Throws<InvalidOperationException>(() =>
            bucket.BeginDeletion(now, TimeSpan.FromHours(1)).RotateCredentials());
    }

    [Fact]
    public void Deleting_a_prepared_instance_is_due_at_once_and_cannot_be_restored()
    {
        var now = new DateTime(2026, 11, 14, 0, 0, 0, DateTimeKind.Utc);
        var prepared = NewService() with { Lifecycle = new PreparedSeaweedFSLifecycle() };

        var deleting = prepared.BeginDeletion(now, TimeSpan.FromDays(7));

        Assert.Equal(now, Assert.IsType<DeletingSeaweedFSLifecycle>(deleting.Lifecycle).DeletionDeadlineUtc);
        Assert.False(deleting.Lifecycle.IsRestorable(now));
        Assert.True(deleting.Lifecycle.IsPurgeDue(now));
    }

    private static SeaweedFSService NewService() => SeaweedFSFactory.Create(
        ObjectId.GenerateNewId().ToString(),
        "test",
        ObjectId.GenerateNewId().ToString(),
        new(SeaweedFSMode.SingleNode, new(10, ObjectId.GenerateNewId().ToString()), new EmbeddedSeaweedFSMetadata()),
        ImmutableHashSet<string>.Empty,
        ObjectId.GenerateNewId().ToString(),
        new(100, 128, 4, 12));
}
