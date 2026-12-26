// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Audit.Domain;
using Pole.Features.Backups.Application.Configuration;
using Pole.Features.Backups.Application.Endpoints.Policies;
using Pole.Features.Backups.Contracts;
using Pole.Features.Backups.Domain;
using Pole.Testing;
using Pole.Workloads;
using Xunit;

namespace Pole.Features.Backups.Tests.Integration;

[Collection("backup-mongo")]
public sealed class BackupAuditTests(
    MongoReplicaSetFixture mongo
) : IAsyncLifetime
{
    private const string Route = "/api/v1/backups";
    private readonly BackupTestSetup setup = new(mongo);

    public Task InitializeAsync() => mongo.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Accepted_backup_requests_are_recorded_once_on_the_source_and_destination_timelines()
    {
        await using var host = await setup.StartAsync();
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var storage = await BackupTestSetup.StorageAsync(client) with { Prefix = "nightly/payments" };
        using var destinationResponse = await client.PostAsJsonAsync(Route + "/destinations", storage);
        destinationResponse.EnsureSuccessStatusCode();
        var destination = (await destinationResponse.Content.ReadFromJsonAsync<BackupDestinationDto>())!;
        var provider = host.Services.GetRequiredService<TestBackupProvider>();
        var type = ResourceTypeId.Create(provider.ResourceType);
        var sourceId = ObjectId.GenerateNewId().ToString();
        await using (var scope = host.Services.CreateAsyncScope())
            await setup.SeedSourceAsync(
                scope.ServiceProvider,
                storage,
                type,
                sourceId,
                ObjectId.GenerateNewId().ToString());
        var input = new BackupPolicyInput("daily", type.Value, sourceId, destination.Id, "0 2 * * *", false, 30);
        using var policyResponse = await client.PostAsJsonAsync(Route + "/policies", input);
        policyResponse.EnsureSuccessStatusCode();
        var policy = (await policyResponse.Content.ReadFromJsonAsync<BackupPolicyDto>())!;
        var archive = await mongo.Database
            .GetCollection<BackupArchive>("BackupArchives")
            .Find(item => item.Id == policy.ArchiveId)
            .SingleAsync();

        using var unchanged = await client.PutAsJsonAsync(
            Route + "/policies/" + policy.Id,
            Body(input, policy.Revision));
        Assert.Equal(HttpStatusCode.OK, unchanged.StatusCode);
        using var changed = await client.PutAsJsonAsync(
            Route + "/policies/" + policy.Id,
            Body(input with { Schedule = "0 3 * * *", RetentionDays = 14 }, policy.Revision));
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        var updated = (await changed.Content.ReadFromJsonAsync<BackupPolicyDto>())!;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var run = await client.PostAsJsonAsync(
                Route + "/policies/" + policy.Id + "/runs",
                new { idempotencyKey = "manual" });
            Assert.Equal(HttpStatusCode.Accepted, run.StatusCode);
        }

        provider.Catalog = [new("copy", DateTimeOffset.UtcNow.AddDays(-1))];
        var restoreRoute = Route + "/archives/" + policy.ArchiveId + "/restores";
        var restoreBody = new
        {
            idempotencyKey = "restore", name = "restored", backupId = "copy", confirmed = true, storageGiB = 20
        };
        using var tooSmall = await client.PostAsJsonAsync(
            restoreRoute,
            new { idempotencyKey = "small", name = "small", backupId = "copy", confirmed = true, storageGiB = 1 });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooSmall.StatusCode);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var restore = await client.PostAsJsonAsync(restoreRoute, restoreBody);
            Assert.Equal(HttpStatusCode.Accepted, restore.StatusCode);
        }

        var operations = await mongo.Database
            .GetCollection<BackupOperation>("BackupOperations")
            .Find(_ => true)
            .ToListAsync();
        var target = Assert.Single(operations.Select(item => item.Work).OfType<RestoreBackupWork>()).Resource;

        using var stale = await client.DeleteAsync(Route + "/policies/" + policy.Id + "?expectedRevision=1");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var deleted = await client.DeleteAsync(
            Route + "/policies/" + policy.Id + "?expectedRevision=" + updated.Revision);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        var stopping = (await client.GetFromJsonAsync<BackupPolicyDto>(Route + "/policies/" + policy.Id))!;
        Assert.True(stopping.Deleting);
        using var repeated = await client.DeleteAsync(
            Route + "/policies/" + policy.Id + "?expectedRevision=" + stopping.Revision);
        Assert.Equal(HttpStatusCode.NoContent, repeated.StatusCode);

        var group = storage.ResourceGroupId;
        var source = new AuditSubjectRecord(type.Value, sourceId, archive.ResourceName, group, null);
        var destinationSubject = new AuditSubjectRecord(
            "pole/backup-destination",
            destination.Id,
            "snapshots",
            group,
            null);
        var policySubject = new AuditSubjectRecord("pole/backup-policy", policy.Id, "daily", group, null);
        var records = await RecordsAsync();
        Assert.All(
            records,
            record => Assert.Equal(
                new UserAuditActorRecord(TestPlatformDefaults.UserId, TestPlatformDefaults.UserEmail),
                record.Actor));
        Assert.Equal(
            [
                "pole/backup-destination.created",
                "pole/backup-policy.created",
                "pole/backup-policy.updated",
                "pole/backup-policy.backup-requested",
                "pole/backup-policy.restore-requested",
                "pole/backup-policy.deletion-requested",
            ],
            records.Select(record => record.ActionId));

        var destinationCreated = records[0];
        Assert.Equal([destinationSubject], destinationCreated.Subjects);
        Assert.Equal(
            [
                new AuditChangeRecord("endpoint", new AuditChangeValuesRecord(null, "https://storage.example")),
                new AuditChangeRecord("bucket", new AuditChangeValuesRecord(null, "service-backups")),
                new AuditChangeRecord("prefix", new AuditChangeValuesRecord(null, "nightly/payments")),
                new AuditChangeRecord("credentials", null),
            ],
            destinationCreated.Changes);

        Assert.Equal([policySubject, source, destinationSubject], records[1].Subjects);
        Assert.Equal(
            [
                new AuditChangeRecord("schedule", new AuditChangeValuesRecord(null, "0 2 * * *")),
                new AuditChangeRecord("suspended", new AuditChangeValuesRecord(null, "false")),
                new AuditChangeRecord("retentionDays", new AuditChangeValuesRecord(null, "30")),
                new AuditChangeRecord("destination", new AuditChangeValuesRecord(null, "snapshots")),
            ],
            records[1].Changes);
        Assert.Equal([policySubject, source, destinationSubject], records[2].Subjects);
        Assert.Equal(
            [
                new AuditChangeRecord("schedule", new AuditChangeValuesRecord("0 2 * * *", "0 3 * * *")),
                new AuditChangeRecord("retentionDays", new AuditChangeValuesRecord("30", "14")),
            ],
            records[2].Changes);
        Assert.Equal([source, policySubject], records[3].Subjects);
        Assert.Empty(records[3].Changes);
        Assert.Equal(
            [source, new AuditSubjectRecord(type.Value, target.Id, "restored", group, null), policySubject],
            records[4].Subjects);
        Assert.Equal(
            [
                new AuditChangeRecord("targetName", new AuditChangeValuesRecord(null, "restored")),
                new AuditChangeRecord("storageGiB", new AuditChangeValuesRecord(null, "20")),
                new AuditChangeRecord("computeProfile", new AuditChangeValuesRecord(null, "Database")),
                new AuditChangeRecord("storageProfile", new AuditChangeValuesRecord(null, "Disk")),
                new AuditChangeRecord("backupId", new AuditChangeValuesRecord(null, "copy")),
            ],
            records[4].Changes);
        Assert.Equal([policySubject, source, destinationSubject], records[5].Subjects);

        // Credential references are recorded by field name only: neither the Secret nor its keys are named.
        var backupDocuments = await mongo.Database
            .GetCollection<BsonDocument>("TenantAuditRecords")
            .Find(Builders<BsonDocument>.Filter.Regex("ActionId", new BsonRegularExpression("^pole/backup-")))
            .ToListAsync();
        Assert.Equal(records.Count, backupDocuments.Count);
        Assert.All(
            backupDocuments,
            document =>
            {
                Assert.DoesNotContain(storage.CredentialSecretId, document.ToJson());
                Assert.DoesNotContain("catalog-private-value", document.ToJson());
            });
        Assert.All(
            records.SelectMany(record => record.Changes).Where(change => change.Values is not null),
            change => Assert.DoesNotContain(
                change.Values!.After,
                new[] { storage.AccessKeyIdKey, storage.SecretAccessKeyKey }));
    }

    [Fact]
    public async Task Refused_destination_requests_and_the_identity_only_update_record_nothing()
    {
        await using var host = await setup.StartAsync();
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var storage = await BackupTestSetup.StorageAsync(client);
        using var created = await client.PostAsJsonAsync(Route + "/destinations", storage);
        created.EnsureSuccessStatusCode();
        var destination = (await created.Content.ReadFromJsonAsync<BackupDestinationDto>())!;
        using var duplicate = await client.PostAsJsonAsync(Route + "/destinations", storage);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        using var update = await client.PutAsJsonAsync(
            Route + "/destinations/" + destination.Id,
            new
            {
                storage.Name, storage.ResourceGroupId, storage.IsolationScopeId, storage.Endpoint, storage.Bucket,
                storage.Prefix, storage.CredentialSecretId, storage.AccessKeyIdKey, storage.SecretAccessKeyKey,
                expectedRevision = destination.Revision,
            });
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        using var stale = await client.DeleteAsync(Route + "/destinations/" + destination.Id + "?expectedRevision=9");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var deleted = await client.DeleteAsync(
            Route + "/destinations/" + destination.Id + "?expectedRevision=" + destination.Revision);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        var subject = new AuditSubjectRecord(
            "pole/backup-destination",
            destination.Id,
            storage.Name,
            storage.ResourceGroupId,
            null);
        var records = await RecordsAsync();
        Assert.Equal(
            ["pole/backup-destination.created", "pole/backup-destination.deleted"],
            records.Select(record => record.ActionId));
        Assert.All(records, record => Assert.Equal([subject], record.Subjects));
        // An empty prefix is not recorded.
        Assert.Equal(["endpoint", "bucket", "credentials"], records[0].Changes.Select(change => change.Field));
        Assert.Empty(records[1].Changes);
    }

    private static UpdateBackupPolicyBody Body(BackupPolicyInput input, long revision) => new(
        input.Name,
        input.ResourceType,
        input.ResourceId,
        input.DestinationId,
        input.Schedule,
        input.Suspended,
        input.RetentionDays,
        revision);

    // Backup records only; resource group and secret records are written by their own features.
    private async Task<List<TenantAuditRecord>> RecordsAsync() =>
        (await mongo.Database.GetCollection<TenantAuditRecord>("TenantAuditRecords").Find(_ => true).ToListAsync())
        .Where(record => record.ActionId.StartsWith("pole/backup-", StringComparison.Ordinal))
        .OrderBy(record => record.OccurredAtUtc)
        .ThenBy(record => record.Id, StringComparer.Ordinal)
        .ToList();
}
