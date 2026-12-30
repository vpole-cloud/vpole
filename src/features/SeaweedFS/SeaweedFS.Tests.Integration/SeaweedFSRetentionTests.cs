// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Audit.Domain;
using Pole.Features.Postgres.Contracts;
using Pole.Features.Quotas.Domain;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.SeaweedFS.Application.Commands;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Endpoints.Buckets;
using Pole.Features.SeaweedFS.Application.Endpoints.Services;
using Pole.Features.SeaweedFS.Application.Lifecycle;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.Secrets.Contracts;
using Pole.Features.SeaweedFS.Tests.Integration.Infrastructure;
using Pole.Testing;
using Xunit;

namespace Pole.Features.SeaweedFS.Tests.Integration;

/// <summary>The retention job scans every tenant, so these cases share a host separate from the API cases.</summary>
[Collection(SeaweedFSCollection.Name)]
public sealed class SeaweedFSRetentionTests(
    SeaweedFSHostFixture fixture
) : SeaweedFSHostTestBase(fixture)
{
    [Fact]
    public async Task Bucket_purge_is_retryable_restore_cannot_resurrect_it_and_name_reuse_follows_confirmation()
    {
        var purge = false;
        Case.Fakes.PurgeBucket = (_, _) => Task.FromResult(
            purge
                ? new PurgeSeaweedFSBucketDataOutcome(new SeaweedFSBucketDataPurged())
                : new PurgeSeaweedFSBucketDataOutcome(
                    new SeaweedFSBucketPurgeRetryableFailure("operator-unavailable")));
        using var client = Case.CreateClient();
        var body = Case.CreateBody();
        using var created = await client.PostAsJsonAsync(Route, body, Json);
        Assert.True(created.StatusCode == HttpStatusCode.Accepted, await created.Content.ReadAsStringAsync());
        var service = (await created.Content.ReadFromJsonAsync<CreateSeaweedFSServiceResponse>(Json))!;
        var bucketRoute = Route + service.SeaweedFSId + "/buckets";
        using var createdBucket = await client.PostAsJsonAsync(bucketRoute, new { name = "assets" }, Json);
        Assert.True(createdBucket.StatusCode == HttpStatusCode.OK, await createdBucket.Content.ReadAsStringAsync());
        var bucket = (await createdBucket.Content.ReadFromJsonAsync<SeaweedFSBucketDto>(Json))!;
        using var rotated = await client.PostAsJsonAsync(
            bucketRoute + "/" + bucket.Id + "/rotate-credentials",
            new { expectedRevision = 1 },
            Json);
        Assert.True(rotated.StatusCode == HttpStatusCode.OK, await rotated.Content.ReadAsStringAsync());
        using var staleDelete = await client.DeleteAsync(bucketRoute + "/" + bucket.Id + "?expectedRevision=1");
        Assert.Equal(HttpStatusCode.Conflict, staleDelete.StatusCode);
        using var deleted = await client.DeleteAsync(bucketRoute + "/" + bucket.Id + "?expectedRevision=2");
        Assert.True(deleted.StatusCode == HttpStatusCode.OK, await deleted.Content.ReadAsStringAsync());
        using var readCredentials = await client.GetAsync(bucketRoute + "/" + bucket.Id + "/credentials");
        Assert.Equal(HttpStatusCode.NotFound, readCredentials.StatusCode);
        Clock.Now = Clock.Now.AddSeconds(2);
        using var scope = Case.Host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<SeaweedFSRetentionJob>().ProcessAsync(CancellationToken.None);
        var stored = await Case.Buckets.Find(x => x.Id == bucket.Id).SingleAsync();
        Assert.IsType<PurgingSeaweedFSLifecycle>(stored.Lifecycle);
        Assert.True(stored.ReservesName);
        // A retryable purge has not removed the bucket yet, so it records nothing.
        Assert.Equal(0, await Case.CountAuditRecordsAsync("pole/seaweedfs-bucket.purged"));
        using var restore = await client.PostAsJsonAsync(
            bucketRoute + "/" + bucket.Id + "/restore",
            new { expectedRevision = stored.Revision },
            Json);
        Assert.Equal(HttpStatusCode.Conflict, restore.StatusCode);
        using var duplicate = await client.PostAsJsonAsync(bucketRoute, new { name = "assets" }, Json);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        purge = true;
        await scope.ServiceProvider.GetRequiredService<SeaweedFSRetentionJob>().ProcessAsync(CancellationToken.None);
        stored = await Case.Buckets.Find(x => x.Id == bucket.Id).SingleAsync();
        Assert.IsType<DeletedSeaweedFSLifecycle>(stored.Lifecycle);
        Assert.False(stored.ReservesName);
        var purged = Assert.Single(
            await Case.AuditRecordsAsync(),
            record => record.ActionId == "pole/seaweedfs-bucket.purged");
        Assert.Equal(new SystemAuditActorRecord("pole/seaweedfs-retention"), purged.Actor);
        Assert.Equal(
            [
                new AuditSubjectRecord("pole/seaweedfs-bucket", bucket.Id, "assets", Case.Group.Id, null),
                new AuditSubjectRecord("pole/seaweedfs", service.SeaweedFSId, "seaweedfs-main", Case.Group.Id, null),
            ],
            purged.Subjects);
        using var reused = await client.PostAsJsonAsync(bucketRoute, new { name = "assets" }, Json);
        Assert.True(reused.StatusCode == HttpStatusCode.OK, await reused.Content.ReadAsStringAsync());
        var replacement = (await reused.Content.ReadFromJsonAsync<SeaweedFSBucketDto>(Json))!;
        Assert.NotEqual(bucket.Id, replacement.Id);
        Assert.NotEqual(bucket.SecretId, replacement.SecretId);
    }

    [Fact]
    public async Task Retention_processes_all_due_buckets_beyond_a_batch_without_future_rows_or_retries_starving_them()
    {
        var calls = 0;
        Case.Fakes.PurgeBucket = (_, _) => Interlocked.Increment(ref calls) == 1
            ? Task.FromException<PurgeSeaweedFSBucketDataOutcome>(
                new HttpRequestException("provider diagnostic containing sensitive data"))
            : Task.FromResult<PurgeSeaweedFSBucketDataOutcome>(new SeaweedFSBucketDataPurged());
        using var client = Case.CreateClient();
        using var created = await client.PostAsJsonAsync(Route, Case.CreateBody(), Json);
        Assert.True(created.StatusCode == HttpStatusCode.Accepted, await created.Content.ReadAsStringAsync());
        var service = (await created.Content.ReadFromJsonAsync<CreateSeaweedFSServiceResponse>(Json))!;
        var now = Clock.Now.UtcDateTime;
        var children = new List<SeaweedFSBucket>();
        foreach (var i in Enumerable.Range(0, 202))
            children.Add(
                new SeaweedFSBucket(
                    ObjectId.GenerateNewId().ToString(),
                    Case.TenantId,
                    service.SeaweedFSId,
                    "bucket-" + i,
                    ObjectId.GenerateNewId().ToString(),
                    1,
                    new DeletingSeaweedFSLifecycle(now.AddDays(-1), i < 101 ? now.AddDays(7) : now.AddSeconds(-1)),
                    true));
        var buckets = Case.Buckets;
        await buckets.InsertManyAsync(children);
        using var scope = Case.Host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<SeaweedFSRetentionJob>().ProcessAsync(CancellationToken.None);
        var stored = await buckets.Find(x => x.TenantId == Case.TenantId).ToListAsync();
        Assert.Equal(101, calls);
        Assert.Equal(101, stored.Count(x => x.Lifecycle is DeletingSeaweedFSLifecycle));
        Assert.Equal(100, stored.Count(x => x.Lifecycle is DeletedSeaweedFSLifecycle));
        Assert.Single(stored, x => x.Lifecycle is PurgingSeaweedFSLifecycle);
    }

    [Fact]
    public async Task An_erased_instance_takes_every_bucket_with_it_before_the_deadline_of_a_bucket()
    {
        Case.Fakes.PurgeBucket = (_, _) =>
            Task.FromResult<PurgeSeaweedFSBucketDataOutcome>(new SeaweedFSBucketDataPurged());
        var instance = await Case.SeedInstanceAsync();
        var (active, deleted) = (await Case.SeedBucketAsync(instance.Id),
            await Case.SeedBucketAsync(instance.Id, "old"));
        Assert.IsType<SeaweedFSBucketDto>(
            (await Case.Create<DeleteSeaweedFSBucketHandler>()
                .HandleAsync(new(instance.Id, deleted.Id, deleted.Revision, Case.TenantId, Case.User))).Value);
        using var client = Case.CreateClient();
        using var deletion = await SeaweedFSTestCase.DeleteAsync(client, instance.Name);
        Assert.Equal(HttpStatusCode.Accepted, deletion.StatusCode);
        using var scope = Case.Host.Services.CreateScope();
        var retention = scope.ServiceProvider.GetRequiredService<SeaweedFSRetentionJob>();
        await retention.ProcessAsync(CancellationToken.None);
        Assert.IsType<DeletingSeaweedFSLifecycle>((await Case.LoadInstanceAsync(instance.Id)).Lifecycle);

        Clock.Now = Clock.Now.AddMilliseconds(500);
        using var erasure = await SeaweedFSTestCase.EraseAsync(client, instance.Name);
        Assert.Equal(HttpStatusCode.Accepted, erasure.StatusCode);
        await retention.ProcessAsync(CancellationToken.None);

        foreach (var bucket in new[] { active, deleted })
            Assert.IsType<DeletedSeaweedFSLifecycle>((await Case.LoadBucketAsync(bucket.Id)).Lifecycle);
        Assert.IsType<PurgingSeaweedFSLifecycle>((await Case.LoadInstanceAsync(instance.Id)).Lifecycle);
        Assert.Equal(
            ResourceDeploymentOperation.Delete,
            (await Case.Collection<ResourceDeployment>("ResourceDeployments")
                .Find(item => item.ResourceId == instance.Id)
                .SingleAsync()).DesiredOperation);
    }

    [Fact]
    public async Task Instance_purge_finishes_buckets_without_the_operator_after_the_native_cleanup_timeout()
    {
        var nativeCalls = 0;
        Case.Fakes.PurgeBucket = (_, _) =>
        {
            Interlocked.Increment(ref nativeCalls);
            return Task.FromResult<PurgeSeaweedFSBucketDataOutcome>(
                new SeaweedFSBucketPurgeRetryableFailure("WaitingForBucketFinalizers"));
        };
        using var client = Case.CreateClient();
        using var created = await client.PostAsJsonAsync(Route, Case.CreateBody(), Json);
        Assert.True(created.StatusCode == HttpStatusCode.Accepted, await created.Content.ReadAsStringAsync());
        var serviceId = (await created.Content.ReadFromJsonAsync<CreateSeaweedFSServiceResponse>(Json))!.SeaweedFSId;
        using var createdBucket = await client.PostAsJsonAsync(
            Route + serviceId + "/buckets",
            new { name = "assets" },
            Json);
        Assert.True(createdBucket.StatusCode == HttpStatusCode.OK, await createdBucket.Content.ReadAsStringAsync());
        var bucketId = (await createdBucket.Content.ReadFromJsonAsync<SeaweedFSBucketDto>(Json))!.Id;
        using var deleted = await SeaweedFSTestCase.DeleteAsync(client, "seaweedfs-main");
        Assert.True(deleted.StatusCode == HttpStatusCode.Accepted, await deleted.Content.ReadAsStringAsync());

        Clock.Now = Clock.Now.AddSeconds(2);
        using var scope = Case.Host.Services.CreateScope();
        var retention = scope.ServiceProvider.GetRequiredService<SeaweedFSRetentionJob>();
        await retention.ProcessAsync(CancellationToken.None);

        var buckets = Case.Buckets;
        var deployments = Case.Collection<ResourceDeployment>("ResourceDeployments");
        Assert.Equal(1, nativeCalls);
        Assert.IsType<PurgingSeaweedFSLifecycle>((await buckets.Find(x => x.Id == bucketId).SingleAsync()).Lifecycle);
        Assert.NotEqual(
            ResourceDeploymentOperation.Delete,
            (await deployments.Find(x => x.ResourceId == serviceId).SingleAsync()).DesiredOperation);

        Clock.Now = Clock.Now.AddHours(1);
        await retention.ProcessAsync(CancellationToken.None);

        var bucket = await buckets.Find(x => x.Id == bucketId).SingleAsync();
        Assert.Equal(1, nativeCalls);
        Assert.IsType<DeletedSeaweedFSLifecycle>(bucket.Lifecycle);
        Assert.Equal(
            ResourceDeploymentOperation.Delete,
            (await deployments.Find(x => x.ResourceId == serviceId).SingleAsync()).DesiredOperation);
    }

    [Fact]
    public async Task
        Existing_metadata_admission_is_atomic_and_cleanup_follows_physical_deletion_before_quota_and_name_release()
    {
        var metadataPurged = false;
        var purgeCalls = 0;
        var claims = Case.Collection<BsonDocument>("TestMetadataClaims");
        var ownClaims = Builders<BsonDocument>.Filter.Eq("TenantId", Case.TenantId);
        Case.Fakes.ClaimMetadata = async (
            request, session,
            ct) =>
        {
            Assert.True(session.IsInTransaction);
            Assert.Equal("filer", request.SourceComponent);
            Assert.Equal(TestPlatformDefaults.DeploymentTargetId, request.Placement.DeploymentTargetId);
            await claims.InsertOneAsync(
                session,
                new BsonDocument { ["_id"] = request.Owner.ResourceId, ["TenantId"] = request.TenantId },
                cancellationToken: ct);
            return new PostgresManagedDatabaseReference(
                ObjectId.GenerateNewId().ToString(),
                request.PostgresClusterId,
                "metadata",
                "metadata_login");
        };
        Case.Fakes.CreateSecret = (
            _, _,
            _) => Task.FromResult<ManagedSecretMutationOutcome>(new ManagedSecretReferenceRejected());
        Case.Fakes.PurgeMetadata = (_, _) =>
        {
            Interlocked.Increment(ref purgeCalls);
            return Task.FromResult(
                metadataPurged
                    ? new PurgePostgresManagedDatabaseOutcome(new PostgresManagedDatabasePurged())
                    : new PurgePostgresManagedDatabaseOutcome(
                        new PostgresManagedDatabasePending(PostgresManagedDatabasePendingReason.PurgePending)));
        };
        using var client = Case.CreateClient();
        var body = Case.CreateBody();
        body = body with
        {
            Mode = SeaweedFSMode.Replicated, Metadata = new SeaweedFSMetadataSpec("shared-ha"),
        };
        using var rejected = await client.PostAsJsonAsync(Route, body, Json);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Equal(0, await claims.CountDocumentsAsync(ownClaims));
        Case.Fakes.CreateSecret = null;
        using var created = await client.PostAsJsonAsync(Route, body, Json);
        Assert.True(created.StatusCode == HttpStatusCode.Accepted, await created.Content.ReadAsStringAsync());
        var response = (await created.Content.ReadFromJsonAsync<CreateSeaweedFSServiceResponse>(Json))!;
        var serviceId = response.SeaweedFSId;
        Assert.Equal(1, await claims.CountDocumentsAsync(ownClaims));
        var services = Case.Instances;
        var service = await services.Find(x => x.Id == serviceId).SingleAsync();
        Assert.Equal(
            MetadataPostgresLocator.Named,
            Assert.IsType<ExistingPostgresSeaweedFSMetadata>(service.Spec.Metadata).PostgresId);
        Assert.Equal(new SeaweedFSQuotaCharge(3000, 3072, 12, 18), service.QuotaCharge);
        using var deleted = await SeaweedFSTestCase.DeleteAsync(client, service.Name);
        Assert.Equal(HttpStatusCode.Accepted, deleted.StatusCode);
        Clock.Now = Clock.Now.AddSeconds(2);
        using var scope = Case.Host.Services.CreateScope();
        var retention = scope.ServiceProvider.GetRequiredService<SeaweedFSRetentionJob>();
        await retention.ProcessAsync(CancellationToken.None);
        Assert.Equal(0, purgeCalls);
        var deployments = Case.Collection<ResourceDeployment>("ResourceDeployments");
        var deployment = await deployments.Find(x => x.ResourceId == serviceId).SingleAsync();
        Assert.Equal(ResourceDeploymentOperation.Delete, deployment.DesiredOperation);
        await deployments.ReplaceOneAsync(
            x => x.Id == deployment.Id,
            deployment with
            {
                State = new DeletedResourceDeploymentState(deployment.DesiredGeneration, Clock.Now.UtcDateTime),
                ObservedGeneration = deployment.DesiredGeneration,
                Endpoints = []
            });
        await retention.ProcessAsync(CancellationToken.None);
        Assert.Equal(1, purgeCalls);
        service = await services.Find(x => x.Id == serviceId).SingleAsync();
        Assert.IsType<PurgingSeaweedFSLifecycle>(service.Lifecycle);
        Assert.True(service.ReservesName);
        Assert.Equal(0, await Case.CountAuditRecordsAsync("pole/seaweedfs.purged"));
        var usage = await Case.Collection<TenantQuotaUsage>("TenantQuotaUsages")
            .Find(x => x.TenantId == Case.TenantId)
            .SingleAsync();
        Assert.Contains(usage.Values, value => value.Key.Value == "CpuMillis" && value.Value == 3000);
        Assert.Contains(usage.Values, value => value.Key.Value == "StorageGb" && value.Value == 18);
        metadataPurged = true;
        await retention.ProcessAsync(CancellationToken.None);
        service = await services.Find(x => x.Id == serviceId).SingleAsync();
        Assert.IsType<DeletedSeaweedFSLifecycle>(service.Lifecycle);
        Assert.False(service.ReservesName);
        var purged = Assert.Single(
            await Case.AuditRecordsAsync(),
            record => record.ActionId == "pole/seaweedfs.purged");
        Assert.Equal(new SystemAuditActorRecord("pole/seaweedfs-retention"), purged.Actor);
        Assert.Equal(
            [new AuditSubjectRecord("pole/seaweedfs", serviceId, "seaweedfs-main", Case.Group.Id, null)],
            purged.Subjects);
        usage = await Case.Collection<TenantQuotaUsage>("TenantQuotaUsages")
            .Find(x => x.TenantId == Case.TenantId)
            .SingleAsync();
        Assert.Empty(usage.Values);
        using var hidden = await client.GetAsync(Route + serviceId);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        using var list = await client.GetAsync(Route);
        Assert.True(list.StatusCode == HttpStatusCode.OK, await list.Content.ReadAsStringAsync());
        var page = (await list.Content.ReadFromJsonAsync<ListSeaweedFSOutcome>(Json))!;
        Assert.Empty(page.Items);
        using var reused = await client.PostAsJsonAsync(Route, body, Json);
        Assert.True(reused.StatusCode == HttpStatusCode.Accepted, await reused.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_failed_purge_record_keeps_the_bucket_purging_until_a_later_run_records_it()
    {
        Case.Fakes.PurgeBucket = (_, _) =>
            Task.FromResult<PurgeSeaweedFSBucketDataOutcome>(new SeaweedFSBucketDataPurged());
        using var client = Case.CreateClient();
        var serviceId = (await Case.CreateInstanceAsync(client)).SeaweedFSId;
        using var createdBucket = await client.PostAsJsonAsync(
            Route + serviceId + "/buckets",
            new { name = "assets" },
            Json);
        var bucket = await SeaweedFSTestCase.ReadAsync<SeaweedFSBucketDto>(createdBucket, HttpStatusCode.OK);
        using var deleted
            = await client.DeleteAsync(Route + serviceId + "/buckets/" + bucket.Id + "?expectedRevision=1");
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Clock.Now = Clock.Now.AddSeconds(2);
        using var scope = Case.Host.Services.CreateScope();
        var retention = scope.ServiceProvider.GetRequiredService<SeaweedFSRetentionJob>();

        Case.Fakes.FailAuditWrites = true;
        await retention.ProcessAsync(CancellationToken.None);

        Assert.IsType<PurgingSeaweedFSLifecycle>((await Case.LoadBucketAsync(bucket.Id)).Lifecycle);
        Assert.Equal(0, await Case.CountAuditRecordsAsync("pole/seaweedfs-bucket.purged"));

        Case.Fakes.FailAuditWrites = false;
        await retention.ProcessAsync(CancellationToken.None);

        Assert.IsType<DeletedSeaweedFSLifecycle>((await Case.LoadBucketAsync(bucket.Id)).Lifecycle);
        Assert.Equal(1, await Case.CountAuditRecordsAsync("pole/seaweedfs-bucket.purged"));
    }

    protected override Task<SeaweedFSTestHost> LoadHostAsync(SeaweedFSHostFixture hosts) => hosts.RetentionAsync();
}
