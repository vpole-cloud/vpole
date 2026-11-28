// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using Pole.Features.SeaweedFS.Domain;
using Xunit;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Endpoints;

namespace Pole.Features.SeaweedFS.Tests;

public sealed class SeaweedFSServiceTests
{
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
        var result = new CreateSeaweedFSBucketValidator().Validate(new CreateSeaweedFSBucketRequest(id, new(name), id));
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

    [Fact]
    public void Create_validation_rejects_missing_storage_and_single_node_external_metadata()
    {
        var validator = new CreateSeaweedFSServiceRequestBodyValidator();
        var group = ObjectId.GenerateNewId().ToString();
        var missing = new CreateSeaweedFSServiceRequestBody(
            "test",
            group,
            new(SeaweedFSMode.SingleNode, null!),
            ImmutableHashSet<string>.Empty);
        Assert.False(validator.Validate(missing).IsValid);
        var incompatible = missing with
        {
            Spec = new(
                SeaweedFSMode.SingleNode,
                new(10, ObjectId.GenerateNewId().ToString()),
                ObjectId.GenerateNewId().ToString())
        };
        Assert.False(validator.Validate(incompatible).IsValid);
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("")]
    [InlineData(" 6560f1f0a1b2c3d4e5f60718")]
    [InlineData("6560F1F0A1B2C3D4E5F60718")]
    public void Create_validation_rejects_non_canonical_existing_metadata_ids(string postgresId)
    {
        var body = new CreateSeaweedFSServiceRequestBody(
            "test",
            ObjectId.GenerateNewId().ToString(),
            new(SeaweedFSMode.Replicated, new(10, ObjectId.GenerateNewId().ToString()), postgresId),
            ImmutableHashSet<string>.Empty);

        Assert.False(new CreateSeaweedFSServiceRequestBodyValidator().Validate(body).IsValid);
    }

    [Fact]
    public void Create_validation_accepts_a_canonical_existing_metadata_id()
    {
        var body = new CreateSeaweedFSServiceRequestBody(
            "test",
            ObjectId.GenerateNewId().ToString(),
            new(
                SeaweedFSMode.Replicated,
                new(10, ObjectId.GenerateNewId().ToString()),
                ObjectId.GenerateNewId().ToString()),
            ImmutableHashSet<string>.Empty);

        Assert.True(new CreateSeaweedFSServiceRequestBodyValidator().Validate(body).IsValid);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("a-tag-that-is-longer-than-thirty-chars")]
    public void Create_and_update_validation_reject_invalid_tags(string? tag)
    {
        var id = ObjectId.GenerateNewId().ToString();
        var tags = ImmutableHashSet.Create<string>(tag!);
        var create = new CreateSeaweedFSServiceRequestBody(
            "test",
            id,
            new(SeaweedFSMode.SingleNode, new(10, id)),
            tags);
        var update = new UpdateSeaweedFSServiceRequest(id, new(1, tags), id);

        Assert.False(new CreateSeaweedFSServiceRequestBodyValidator().Validate(create).IsValid);
        Assert.False(new UpdateSeaweedFSServiceValidator().Validate(update).IsValid);
    }
}
