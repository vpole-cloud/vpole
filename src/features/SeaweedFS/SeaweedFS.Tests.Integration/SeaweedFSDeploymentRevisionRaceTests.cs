// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Endpoints.Buckets;
using Pole.Features.SeaweedFS.Application.Endpoints.Services;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.SeaweedFS.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Features.SeaweedFS.Tests.Integration;

/// <summary>
///     The reconciler advances a deployment's revision on its own. A request must not fail because that happened
///     between the read of the placement and the transaction.
/// </summary>
[Collection(SeaweedFSCollection.Name)]
public sealed class SeaweedFSDeploymentRevisionRaceTests(
    SeaweedFSHostFixture fixture
) : SeaweedFSHostTestBase(fixture)
{
    private const int MaxAttempts = 3;
    private const string ChangedEvent = "pole.seaweedfs/v1/seaweedfs-service-changed";
    private int _reads;

    public static TheoryData<string> Operations =>
    [
        "update-tags", "delete", "restore", "create-bucket", "delete-bucket", "restore-bucket", "rotate-bucket",
    ];

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task A_change_accepts_a_revision_advanced_after_its_read(string operation)
    {
        var target = await SeedAsync(operation);
        var before = await ReadWritesAsync(target);

        var result = await ChangeAsync(operation, target, AfterRead(_ => AdvanceRevisionAsync(target), times: 1));

        Assert.True(result is SeaweedFSServiceDto or SeaweedFSBucketDto, $"Unexpected result: {result}");
        Assert.Equal(2, _reads);
        Assert.Equal(
            before with
            {
                InstanceRevision = before.InstanceRevision + 1,
                BucketRevisions = before.BucketRevisions + (operation.EndsWith("bucket", StringComparison.Ordinal) ? 1 : 0),
                Events = before.Events + 1,
                AuditRecords = before.AuditRecords + 1,
            },
            await ReadWritesAsync(target));
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task A_change_reports_the_conflict_without_writes_after_its_last_attempt(string operation)
    {
        var target = await SeedAsync(operation);
        var before = await ReadWritesAsync(target);

        var result = await ChangeAsync(
            operation,
            target,
            AfterRead(_ => AdvanceRevisionAsync(target), times: int.MaxValue));

        Assert.Equal(SeaweedFSConflict.DeploymentChanged, result);
        Assert.Equal(MaxAttempts, _reads);
        Assert.Equal(before, await ReadWritesAsync(target));
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task A_repeated_attempt_still_refuses_a_change_by_somebody_else(string operation)
    {
        var target = await SeedAsync(operation);
        Writes? afterOther = null;
        var changes = AfterRead(
            async read =>
            {
                if (read == 1)
                {
                    await AdvanceRevisionAsync(target);
                    return;
                }

                // Somebody else makes the same change first, so the revision that the client sent is outdated.
                var other = await ChangeAsync(operation, target, Case.Create<SeaweedFSInstanceChanges>());
                Assert.True(other is SeaweedFSServiceDto or SeaweedFSBucketDto, $"Unexpected result: {other}");
                afterOther = await ReadWritesAsync(target);
            },
            times: 2);

        var result = await ChangeAsync(operation, target, changes);

        Assert.Equal(
            operation == "create-bucket" ? SeaweedFSConflict.BucketNameTaken : SeaweedFSConflict.Revision,
            result);
        Assert.Equal(2, _reads);
        Assert.Equal(afterOther, await ReadWritesAsync(target));
    }

    [Fact]
    public async Task A_change_is_not_repeated_when_the_placement_cannot_take_it()
    {
        var target = await SeedAsync("update-tags");
        var before = await ReadWritesAsync(target);
        var load = Case.Service<LoadResourceDeployment>();
        LoadResourceDeployment counted = (request, ct) =>
        {
            _reads++;
            return load(request, ct);
        };
        RequestExactResourceDeploymentApply deleting = (request, _, _) =>
            Task.FromResult<ResourceDeploymentMutationOutcome>(
                new ResourceDeploymentMutationError(
                    new ResourceDeploymentPendingDeletion(request.ResourceId, request.ResourceDeploymentId)));

        var result = await ChangeAsync(
            "update-tags",
            target,
            Case.Create<SeaweedFSInstanceChanges>(counted, deleting));

        Assert.Equal(SeaweedFSConflict.PlacementUnavailable, result);
        Assert.Equal(1, _reads);
        Assert.Equal(before, await ReadWritesAsync(target));
    }

    /// <summary>An instance with one bucket, in the state that the operation starts from.</summary>
    private async Task<Target> SeedAsync(string operation)
    {
        var instance = await Case.SeedInstanceAsync();
        var bucket = await Case.SeedBucketAsync(instance.Id);
        var target = await ReloadAsync(instance.Id, bucket.Id);
        var preparation = operation switch
        {
            "restore" => "delete",
            "restore-bucket" => "delete-bucket",
            _ => null,
        };
        if (preparation is null)
            return target;
        var prepared = await ChangeAsync(preparation, target, Case.Create<SeaweedFSInstanceChanges>());
        Assert.True(prepared is SeaweedFSServiceDto or SeaweedFSBucketDto, $"Unexpected result: {prepared}");
        return await ReloadAsync(instance.Id, bucket.Id);
    }

    private async Task<Target> ReloadAsync(string instanceId, string bucketId) => new(
        await Case.LoadInstanceAsync(instanceId),
        await Case.LoadBucketAsync(bucketId));

    private async Task<object?> ChangeAsync(string operation, Target target, SeaweedFSInstanceChanges changes)
    {
        var (instance, bucket) = target;
        var instances = Case.Create<SeaweedFSServiceMutations>(changes);
        var buckets = Case.Create<SeaweedFSBucketMutations>(changes);
        return operation switch
        {
            "update-tags" => (await Case.Create<UpdateSeaweedFSServiceHandler>(instances)
                .HandleAsync(new(instance.Id, new(instance.Revision, ["blue"]), Case.TenantId, Case.User))).Value,
            "delete" => (await Case.Create<DeleteSeaweedFSServiceHandler>(instances)
                .HandleAsync(new(instance.Id, instance.Revision, Case.TenantId, Case.User))).Value,
            "restore" => (await Case.Create<RestoreSeaweedFSServiceHandler>(instances)
                .HandleAsync(new(instance.Id, new(instance.Revision), Case.TenantId, Case.User))).Value,
            "create-bucket" => (await Case.Create<CreateSeaweedFSBucketHandler>(buckets)
                .HandleAsync(new(instance.Id, new("second"), Case.TenantId, Case.User))).Value,
            "delete-bucket" => (await Case.Create<DeleteSeaweedFSBucketHandler>(buckets)
                .HandleAsync(new(instance.Id, bucket.Id, bucket.Revision, Case.TenantId, Case.User))).Value,
            "restore-bucket" => (await Case.Create<RestoreSeaweedFSBucketHandler>(buckets)
                .HandleAsync(new(instance.Id, bucket.Id, new(bucket.Revision), Case.TenantId, Case.User))).Value,
            "rotate-bucket" => (await Case.Create<RotateSeaweedFSBucketCredentialsHandler>(buckets)
                .HandleAsync(new(instance.Id, bucket.Id, new(bucket.Revision), Case.TenantId, Case.User))).Value,
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };
    }

    /// <summary>Runs an interruption after each of the first reads of the placement, before the transaction.</summary>
    private SeaweedFSInstanceChanges AfterRead(Func<int, Task> interrupt, int times)
    {
        var load = Case.Service<LoadResourceDeployment>();
        LoadResourceDeployment interrupted = async (request, ct) =>
        {
            var placement = await load(request, ct);
            if (++_reads <= times)
                await interrupt(_reads);
            return placement;
        };
        return Case.Create<SeaweedFSInstanceChanges>(interrupted);
    }

    private async Task AdvanceRevisionAsync(Target target)
    {
        var write = await Case.Collection<ResourceDeployment>("ResourceDeployments")
            .UpdateOneAsync(
                item => item.TenantId == Case.TenantId && item.ResourceId == target.Instance.Id,
                Builders<ResourceDeployment>.Update.Inc(item => item.Revision, 1));
        Assert.Equal(1, write.ModifiedCount);
    }

    private async Task<Writes> ReadWritesAsync(Target target) => new(
        (await Case.LoadInstanceAsync(target.Instance.Id)).Revision,
        (await Case.Buckets.Find(item => item.SeaweedFSId == target.Instance.Id).ToListAsync()).Sum(item => item.Revision),
        await Case.CountEventsAsync(ChangedEvent),
        (await Case.AuditRecordsAsync()).Count);

    private sealed record Target(
        SeaweedFSService Instance,
        SeaweedFSBucket Bucket
    );

    private sealed record Writes(
        long InstanceRevision,
        long BucketRevisions,
        long Events,
        int AuditRecords
    );
}
