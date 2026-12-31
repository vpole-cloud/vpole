// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Audit.Domain;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Endpoints.Buckets;
using Pole.Features.SeaweedFS.Application.Endpoints.Services;
using Pole.Features.SeaweedFS.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Features.SeaweedFS.Tests.Integration;

[Collection(SeaweedFSCollection.Name)]
public sealed class SeaweedFSAuditTests(
    SeaweedFSHostFixture fixture
) : SeaweedFSHostTestBase(fixture)
{
    [Fact]
    public async Task Accepted_instance_and_bucket_changes_record_the_user_once()
    {
        using var client = Case.CreateClient();
        var id = (await Case.CreateInstanceAsync(client)).SeaweedFSId;
        var instance = Route + id;
        await Accepted(SeaweedFSTestCase.ChangeAsync(client, "seaweedfs-main", new { tags = new[] { "blue" } }));
        // An identical repeat is idempotent and records nothing.
        await Accepted(SeaweedFSTestCase.ChangeAsync(client, "seaweedfs-main", new { tags = new[] { "blue" } }));

        using var createdBucket = await client.PostAsJsonAsync(instance + "/buckets", new { name = "assets" }, Json);
        var bucket = await SeaweedFSTestCase.ReadAsync<SeaweedFSBucketDto>(createdBucket, HttpStatusCode.OK);
        var bucketRoute = instance + "/buckets/" + bucket.Id;
        await Ok(client.PostAsJsonAsync(bucketRoute + "/rotate-credentials", new { expectedRevision = 1 }, Json));
        var credentials = await SeaweedFSTestCase.ReadAsync<SeaweedFSCredentialsDto>(
            await client.GetAsync(bucketRoute + "/credentials"),
            HttpStatusCode.OK);
        await Ok(client.DeleteAsync(bucketRoute + "?expectedRevision=2"));
        using (var repeated = await client.DeleteAsync(bucketRoute + "?expectedRevision=3"))
            Assert.Equal(HttpStatusCode.Conflict, repeated.StatusCode);
        await Ok(client.PostAsJsonAsync(bucketRoute + "/restore", new { expectedRevision = 3 }, Json));

        await Accepted(SeaweedFSTestCase.DeleteAsync(client, "seaweedfs-main"));
        await Accepted(SeaweedFSTestCase.DeleteAsync(client, "seaweedfs-main"));
        await Accepted(SeaweedFSTestCase.RestoreAsync(client, "seaweedfs-main"));

        // An erasure names the user; the retention job records the end of it.
        await Ok(client.DeleteAsync(bucketRoute + "?expectedRevision=4"));
        await Ok(client.PostAsJsonAsync(bucketRoute + "/erase", new { expectedRevision = 5 }, Json));
        await Ok(client.PostAsJsonAsync(bucketRoute + "/erase", new { expectedRevision = 6 }, Json));
        await Accepted(SeaweedFSTestCase.DeleteAsync(client, "seaweedfs-main"));
        await Accepted(SeaweedFSTestCase.EraseAsync(client, "seaweedfs-main"));
        await Accepted(SeaweedFSTestCase.EraseAsync(client, "seaweedfs-main"));

        var records = await Case.AuditRecordsAsync();
        Assert.Equal(
            [
                "pole/seaweedfs.created",
                "pole/seaweedfs.updated",
                "pole/seaweedfs-bucket.created",
                "pole/seaweedfs-bucket.credentials-rotated",
                "pole/seaweedfs-bucket.credentials-read",
                "pole/seaweedfs-bucket.deletion-requested",
                "pole/seaweedfs-bucket.restored",
                "pole/seaweedfs.deletion-requested",
                "pole/seaweedfs.restored",
                "pole/seaweedfs-bucket.deletion-requested",
                "pole/seaweedfs-bucket.erasure-requested",
                "pole/seaweedfs.deletion-requested",
                "pole/seaweedfs.erasure-requested",
            ],
            records.Select(record => record.ActionId));
        var service = new AuditSubjectRecord("pole/seaweedfs", id, "seaweedfs-main", Case.Group.Id, null);
        Assert.All(
            records,
            record =>
            {
                Assert.Equal(new UserAuditActorRecord(Case.User.UserId, Case.User.Email), record.Actor);
                if (record.ActionId.StartsWith("pole/seaweedfs-bucket.", StringComparison.Ordinal))
                    Assert.Equal(
                        [
                            new AuditSubjectRecord("pole/seaweedfs-bucket", bucket.Id, "assets", Case.Group.Id, null),
                            service
                        ],
                        record.Subjects);
                else
                    Assert.Equal([service], record.Subjects);
                var stored = record.ToBsonDocument().ToJson();
                Assert.DoesNotContain(credentials.AccessKey, stored, StringComparison.Ordinal);
                Assert.DoesNotContain(credentials.SecretKey, stored, StringComparison.Ordinal);
            });
        Assert.Equal(
            [
                new AuditChangeRecord("mode", new AuditChangeValuesRecord(null, "SingleNode")),
                new AuditChangeRecord("storage.sizeGb", new AuditChangeValuesRecord(null, "5")),
                new AuditChangeRecord("storage.profile", new AuditChangeValuesRecord(null, "Standard")),
                new AuditChangeRecord("computeProfile", new AuditChangeValuesRecord(null, "Default")),
                new AuditChangeRecord("metadata", new AuditChangeValuesRecord(null, "embedded")),
            ],
            records[0].Changes);
        Assert.Equal([new AuditChangeRecord("tags", null)], records[1].Changes);
        Assert.Equal([new AuditChangeRecord("version", new AuditChangeValuesRecord("1", "2"))], records[3].Changes);
        Assert.Equal(
            [AuditRecordVisibility.Administrators, AuditRecordVisibility.Administrators],
            records.Where(record => record.ActionId.Contains("credentials", StringComparison.Ordinal))
                .Select(record => record.Visibility));
    }

    [Fact]
    public async Task A_failed_audit_write_returns_no_credential_and_leaves_no_record()
    {
        using var client = Case.CreateClient();
        var instance = Route + (await Case.CreateInstanceAsync(client)).SeaweedFSId;
        using var createdBucket = await client.PostAsJsonAsync(instance + "/buckets", new { name = "assets" }, Json);
        var bucket = await SeaweedFSTestCase.ReadAsync<SeaweedFSBucketDto>(createdBucket, HttpStatusCode.OK);
        var recorded = (await Case.AuditRecordsAsync()).Count;
        Case.Fakes.FailAuditWrites = true;

        foreach (var route in new[] { instance + "/credentials", instance + "/buckets/" + bucket.Id + "/credentials" })
        {
            using var response = await client.GetAsync(route);
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("accessKey", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secretKey", body, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(recorded, (await Case.AuditRecordsAsync()).Count);
    }

    [Fact]
    public async Task A_failed_audit_write_rolls_back_the_change_it_records()
    {
        using var client = Case.CreateClient();
        var id = (await Case.CreateInstanceAsync(client)).SeaweedFSId;
        var instance = await Case.LoadInstanceAsync(id);
        var recorded = (await Case.AuditRecordsAsync()).Count;
        Case.Fakes.FailAuditWrites = true;

        using var created = await client.PostAsJsonAsync(Route + id + "/buckets", new { name = "assets" }, Json);

        Assert.Equal(HttpStatusCode.InternalServerError, created.StatusCode);
        Assert.Equal(instance.Revision, (await Case.LoadInstanceAsync(id)).Revision);
        Assert.Equal(0, await Case.Buckets.CountDocumentsAsync(bucket => bucket.SeaweedFSId == id));
        Assert.Equal(recorded, (await Case.AuditRecordsAsync()).Count);
    }

    private static Task Ok(Task<HttpResponseMessage> request) => Answers(request, HttpStatusCode.OK);

    private static Task Accepted(Task<HttpResponseMessage> request) => Answers(request, HttpStatusCode.Accepted);

    private static async Task Answers(Task<HttpResponseMessage> request, HttpStatusCode expected)
    {
        using var response = await request;
        Assert.True(response.StatusCode == expected, await response.Content.ReadAsStringAsync());
    }
}
