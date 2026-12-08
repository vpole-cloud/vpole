// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Nodes;
using Hangfire.Mongo;
using Hangfire.Mongo.Migration.Strategies;
using Hangfire.Mongo.Migration.Strategies.Backup;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Kubernetes;
using Pole.Features.SeaweedFS.Application.Kubernetes;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.Secrets.Contracts;
using Pole.Features.SeaweedFS.Tests.Integration.Infrastructure;
using Pole.Testing.Kubernetes;
using Xunit;

namespace Pole.Features.SeaweedFS.Tests.Integration;

[Collection(SeaweedFSCollection.Name)]
public sealed class SeaweedFSBucketConcurrencyTests(
    SeaweedFSHostFixture fixture
) : SeaweedFSHostTestBase(fixture)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Purge_waits_for_inflight_apply_and_stale_snapshots_cannot_capture_a_reused_name(bool active)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = cancellation.Token;
        var buckets = Case.Buckets;
        var now = DateTime.UtcNow;
        var stale = new SeaweedFSBucket(
            ObjectId.GenerateNewId().ToString(),
            Case.TenantId,
            ObjectId.GenerateNewId().ToString(),
            "app-assets",
            ObjectId.GenerateNewId().ToString(),
            1,
            active ? new ActiveSeaweedFSLifecycle() : new DeletingSeaweedFSLifecycle(now, now),
            true);
        await buckets.InsertOneAsync(stale, cancellationToken: ct);
        var api = new FakeKubernetesApi().AddNamespace("cell");
        foreach (var (plural, kind) in new[]
                 {
                     ("buckets", "Bucket"), ("s3identities", "S3Identity"), ("s3credentials", "S3Credentials"),
                     ("s3policies", "S3Policy"), ("s3policybindings", "S3PolicyBinding")
                 })
            api.RegisterCustomResource("seaweed.seaweedfs.com", "v1", plural, kind);
        // The first native write is held until the purge below has tried to start.
        var firstWrite = api.Gate(request => request.Verb == "create");
        using var client = api.CreateClient();
        var options = new SeaweedFSClusterManifestOptions(
            "seaweed",
            "cell",
            SeaweedFSMode.SingleNode,
            10,
            null!,
            null!,
            new WorkloadIdentityLabels(
                stale.TenantId,
                "group",
                "scope",
                "cell",
                "target",
                "SeaweedFS",
                stale.SeaweedFSId,
                "deployment"),
            "bootstrap",
            "filer",
            "metadata");
        var objects = new SeaweedFSCustomObjects(client, options.Namespace, options.Identity.ToDictionary(), 1);
        var first = Reconciler();
        var second = Reconciler();
        var inflight = first.ApplyAsync(objects, options, stale, ct);
        try
        {
            await firstWrite.Reached.WaitAsync(ct);
            var purging = stale with { Revision = 2, Lifecycle = new PurgingSeaweedFSLifecycle(now, now) };
            await buckets.ReplaceOneAsync(x => x.Id == stale.Id, purging, cancellationToken: ct);
            var requests = api.Requests.Count;
            Assert.False(await second.PurgeAsync(objects, purging, ct).WaitAsync(TimeSpan.FromSeconds(2), ct));
            Assert.Equal(requests, api.Requests.Count);
        }
        finally
        {
            firstWrite.Release();
            await inflight.WaitAsync(ct);
        }

        // Each deletion remains pending until a later GET confirms finalizer completion.
        var purged = false;
        for (var attempt = 0; attempt < 6 && !purged; attempt++)
            purged = await second.PurgeAsync(objects, stale, ct);
        Assert.True(purged);
        Assert.Empty(Resources());

        // The durable Purging intent fences a delayed apply even before finalization commits.
        var afterPurge = api.Requests.Count;
        Assert.True(await first.ApplyAsync(objects, options, stale, ct));
        Assert.Equal(afterPurge, api.Requests.Count);
        await buckets.ReplaceOneAsync(
            x => x.Id == stale.Id,
            stale with { Revision = 3, Lifecycle = new DeletedSeaweedFSLifecycle(now), ReservesName = false },
            cancellationToken: ct);
        var replacement = stale with
        {
            Id = ObjectId.GenerateNewId().ToString(), Lifecycle = new ActiveSeaweedFSLifecycle()
        };
        await buckets.InsertOneAsync(replacement, cancellationToken: ct);
        Assert.False(
            await second.ApplyAsync(objects, options, replacement, ct)); // Projection intentionally unavailable.
        var afterReuse = api.Requests.Count;
        Assert.True(await first.ApplyAsync(objects, options, stale, ct));
        Assert.Equal(afterReuse, api.Requests.Count);
        Assert.True(await first.PurgeAsync(objects, stale, ct));
        var bucket = Assert.Single(Resources(), x => (string?)x["kind"] == "Bucket");
        Assert.Equal(SeaweedFSNames.Bucket(replacement.Id), (string?)bucket["metadata"]?["name"]);
        Assert.Equal(stale.Name, (string?)bucket["spec"]?["name"]);
        Assert.DoesNotContain(Resources(), x => (string?)x["kind"] is "S3Policy" or "S3PolicyBinding");

        JsonObject[] Resources() =>
        [
            .. new[] { "buckets", "s3identities", "s3credentials", "s3policies", "s3policybindings" }
                .SelectMany(plural => api.List("seaweed.seaweedfs.com/v1", plural, "cell"))
        ];

        SeaweedFSBucketReconciler Reconciler() => new(
            (_, _) => Task.FromResult<EnsureManagedSecretProjectionOutcome>(new ManagedSecretUnavailable()),
            (_, _) => throw new InvalidOperationException("No key should be read without a projection."),
            Operations());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_or_cancelled_native_operation_releases_the_lock_on_its_acquiring_thread(bool cancelled)
    {
        var bucket = new SeaweedFSBucket(
            ObjectId.GenerateNewId().ToString(),
            Case.TenantId,
            ObjectId.GenerateNewId().ToString(),
            "app-assets",
            "secret",
            1,
            new ActiveSeaweedFSLifecycle(),
            true);
        // The single-bucket read is deliberately absent; the operation still exercises release.
        var operations = new SeaweedFSBucketOperations(
            Storage(),
            (
                _, _,
                _, _) => Task.FromResult<SeaweedFSBucket?>(null));
        using var cancellation = new CancellationTokenSource();
        var exception = await Record.ExceptionAsync(() => operations.RunAsync(
            bucket,
            async _ =>
            {
                await Task.Yield();
                if (cancelled)
                {
                    cancellation.Cancel();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellation.Token);
                }

                throw new InvalidOperationException("Native failure");
            },
            cancellation.Token));
        Assert.NotNull(exception);
        if (cancelled)
            Assert.IsAssignableFrom<OperationCanceledException>(exception);
        else
            Assert.IsType<InvalidOperationException>(exception);
        // A dedicated new worker cannot mask a leaked Mongo lock through thread-local nesting.
        await Task.Factory
            .StartNew(
                () =>
                {
                    using var connection = Storage().GetConnection();
                    using var bucketLock = connection.AcquireDistributedLock(
                        $"pole:seaweedfs:bucket:{bucket.TenantId}:{bucket.SeaweedFSId}:{bucket.Id}",
                        TimeSpan.Zero);
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default)
            .WaitAsync(TimeSpan.FromSeconds(5));
    }

    private SeaweedFSBucketOperations Operations()
    {
        var reads = new MongoSeaweedFSReads(
            Case.Instances,
            Case.Buckets);
        return new SeaweedFSBucketOperations(Storage(), reads.BucketAsync);
    }

    private MongoStorage Storage() => new(
        Case.Host.Database.Client,
        Case.Host.Database.DatabaseNamespace.DatabaseName,
        new MongoStorageOptions
        {
            Prefix = "seaweedfs-bucket-tests", CheckConnection = false,
            MigrationOptions = new MongoMigrationOptions
            {
                MigrationStrategy = new MigrateMongoMigrationStrategy(),
                BackupStrategy = new CollectionMongoBackupStrategy()
            }
        });
}
