// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using Pole.Features.SeaweedFS.Application.Mongo;
using Pole.Features.SeaweedFS.Domain;
using Pole.Multitenancy.Primitives;
using Xunit;

namespace Pole.Features.SeaweedFS.Tests;

public sealed class SeaweedFSGroupOwnershipTests
{
    [Fact]
    public void An_instance_is_owned_by_its_resource_group()
    {
        var service = NewService();

        IResourceGroupOwned owned = service;
        Assert.Equal(service.ResourceGroupId, owned.ResourceGroupId);
        Assert.Equal(service.TenantId, owned.TenantId);
    }

    [Fact]
    public void A_replacement_cannot_move_the_instance_to_another_group()
    {
        var service = NewService();
        var moved = service with { ResourceGroupId = ObjectId.GenerateNewId().ToString() };

        var error = Assert.Throws<InvalidOperationException>(() =>
            SeaweedFSReplacements.EnsureSameOwnership(service, moved));
        Assert.Contains("resource group", error.Message);
        Assert.Throws<InvalidOperationException>(() => SeaweedFSReplacements.EnsureSameOwnership(
            service,
            service with { TenantId = ObjectId.GenerateNewId().ToString() }));
        SeaweedFSReplacements.EnsureSameOwnership(service, service.NextRevision());
    }

    [Fact]
    public void A_bucket_replacement_cannot_move_the_bucket_to_another_instance()
    {
        var service = NewService();
        var bucket = SeaweedFSBucket.Create(
            service.TenantId,
            service.Id,
            "assets",
            ObjectId.GenerateNewId().ToString());
        var moved = bucket with { SeaweedFSId = ObjectId.GenerateNewId().ToString() };

        var error = Assert.Throws<InvalidOperationException>(() =>
            SeaweedFSReplacements.EnsureSameOwnership(bucket, moved));
        Assert.Contains("instance", error.Message);
        SeaweedFSReplacements.EnsureSameOwnership(bucket, bucket with { Revision = bucket.Revision + 1 });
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
