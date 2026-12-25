// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using MongoDB.Bson;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.SeaweedFS.Tests.Integration.Infrastructure;
using Xunit;
using static Pole.Features.SeaweedFS.Tests.Integration.Infrastructure.SeaweedFSTestCase;

namespace Pole.Features.SeaweedFS.Tests.Integration;

/// <summary>The change and the restore by name, from HTTP to the stored instance.</summary>
[Collection(SeaweedFSCollection.Name)]
public sealed class SeaweedFSChangeEndpointTests(
    SeaweedFSHostFixture fixture
) : SeaweedFSHostTestBase(fixture)
{
    private const string Name = "seaweedfs-main";
    private const string ChangedEvent = "pole.seaweedfs/v1/seaweedfs-service-changed";
    private static readonly object Blue = new { tags = new[] { "blue" } };

    [Fact]
    public async Task A_change_needs_the_version_that_the_read_returned()
    {
        var instance = await Case.SeedInstanceAsync();
        using var client = Case.CreateClient();
        var current = await ReadETagAsync(client, instance.Id);
        Assert.Equal(ETag(instance), current);

        // The test server drops an empty header, which Kestrel passes on; ResourceETagTests covers it.
        foreach (var stale in new[]
                 {
                     $"\"{instance.Id}.{instance.Revision + 1}\"", $"\"{ObjectId.GenerateNewId()}.{instance.Revision}\"",
                     "W/" + current, "\"1\"",
                 })
        {
            await AssertProblemAsync(
                ChangeAsync(client, Name, Blue, stale),
                HttpStatusCode.PreconditionFailed,
                "seaweedfs.revision-changed");
        }

        Assert.Equal(instance.Revision, (await Case.LoadInstanceAsync(instance.Id)).Revision);

        await AssertAcceptedAsync(ChangeAsync(client, Name, Blue, current), instance.Id);
        await AssertAcceptedAsync(ChangeAsync(client, Name, new { tags = new[] { "green" } }), instance.Id);

        var changed = await Case.LoadInstanceAsync(instance.Id);
        Assert.Equal((instance.Revision + 2, "green"), (changed.Revision, Assert.Single(changed.Tags)));
        Assert.Equal(ETag(changed), await ReadETagAsync(client, instance.Id));
        Assert.Equal(2, await Case.CountEventsAsync(ChangedEvent));
    }

    [Fact]
    public async Task Saving_the_same_tags_changes_nothing_but_still_checks_the_version()
    {
        var instance = await Case.SeedInstanceAsync();
        using var client = Case.CreateClient();
        await AssertAcceptedAsync(ChangeAsync(client, Name, Blue), instance.Id);
        var stored = await Case.LoadInstanceAsync(instance.Id);
        var records = (await Case.AuditRecordsAsync()).Count;

        await AssertAcceptedAsync(ChangeAsync(client, Name, Blue), instance.Id);
        await AssertAcceptedAsync(ChangeAsync(client, Name, Blue, ETag(stored)), instance.Id);
        await AssertProblemAsync(
            ChangeAsync(client, Name, Blue, ETag(instance)),
            HttpStatusCode.PreconditionFailed,
            "seaweedfs.revision-changed");

        Assert.Equal(stored.Revision, (await Case.LoadInstanceAsync(instance.Id)).Revision);
        Assert.Equal(1, await Case.CountEventsAsync(ChangedEvent));
        Assert.Equal(records, (await Case.AuditRecordsAsync()).Count);
    }

    [Fact]
    public async Task A_fixed_field_may_be_repeated_but_not_changed()
    {
        var instance = await Case.SeedInstanceAsync();
        using var client = Case.CreateClient();
        var size = instance.Spec.Storage.SizeGb;
        foreach (var (field, body) in new (string, object)[]
                 {
                     ("mode", new { tags = Tags(), mode = "Replicated" }),
                     ("storage.sizeGb",
                         new { tags = Tags(), storage = new { sizeGb = size + 1, profile = SeaweedFSTestData.StorageProfileName } }),
                     ("storage.profile", new { tags = Tags(), storage = new { sizeGb = size, profile = "missing" } }),
                     ("storage.profile", new { tags = Tags(), storage = new { sizeGb = size, profile = "Not a name" } }),
                     ("placement.computeProfile", new { tags = Tags(), placement = new { computeProfile = "missing" } }),
                     ("metadata.postgresCluster", new { tags = Tags(), metadata = new { postgresCluster = "other" } }),
                 })
        {
            var problem = await AssertProblemAsync(
                ChangeAsync(client, Name, body),
                HttpStatusCode.UnprocessableEntity,
                "seaweedfs.fixed-after-creation");
            Assert.Equal(field, problem.GetProperty("field").GetString());
        }

        Assert.Equal(instance.Revision, (await Case.LoadInstanceAsync(instance.Id)).Revision);

        await AssertAcceptedAsync(
            ChangeAsync(
                client,
                Name,
                new
                {
                    tags = Tags(),
                    mode = instance.Spec.Mode.ToString(),
                    storage = new { sizeGb = size, profile = SeaweedFSTestData.StorageProfileName },
                    placement = new { computeProfile = SeaweedFSTestData.ComputeProfileName },
                }),
            instance.Id);
        Assert.Equal(Tags(), (await Case.LoadInstanceAsync(instance.Id)).Tags);

        static string[] Tags() => ["changed"];
    }

    [Fact]
    public async Task A_restore_brings_a_deleted_instance_back_until_its_deadline()
    {
        var instance = await Case.SeedInstanceAsync();
        using var client = Case.CreateClient();
        await AssertProblemAsync(RestoreAsync(client, Name), HttpStatusCode.Conflict, "seaweedfs.restore-unavailable");

        await DeleteAsync(client, instance);
        var deleting = await Case.LoadInstanceAsync(instance.Id);
        await AssertProblemAsync(ChangeAsync(client, Name, Blue), HttpStatusCode.Conflict, "seaweedfs.update-unavailable");
        await AssertProblemAsync(
            RestoreAsync(client, Name, ETag(instance)),
            HttpStatusCode.PreconditionFailed,
            "seaweedfs.revision-changed");
        await AssertAcceptedAsync(RestoreAsync(client, Name, ETag(deleting)), instance.Id);
        var restored = await Case.LoadInstanceAsync(instance.Id);
        Assert.IsType<ActiveSeaweedFSLifecycle>(restored.Lifecycle);
        Assert.Equal(deleting.Revision + 1, restored.Revision);
        Assert.Equal(instance.QuotaCharge, restored.QuotaCharge);
        Assert.Equal(2, await Case.CountEventsAsync(ChangedEvent));

        await DeleteAsync(client, restored);
        Clock.Now = Clock.Now.AddSeconds(1);
        await AssertProblemAsync(RestoreAsync(client, Name), HttpStatusCode.Conflict, "seaweedfs.restore-unavailable");
        Assert.IsType<DeletingSeaweedFSLifecycle>((await Case.LoadInstanceAsync(instance.Id)).Lifecycle);
    }

    [Fact]
    public async Task An_instance_is_named_and_not_identified_by_its_ID()
    {
        var instance = await Case.SeedInstanceAsync();
        using var client = Case.CreateClient();
        foreach (var name in new[] { instance.Id, "missing", "Not-A-Name" })
        {
            await AssertProblemAsync(ChangeAsync(client, name, Blue), HttpStatusCode.NotFound, "seaweedfs.not-found");
            await AssertProblemAsync(RestoreAsync(client, name), HttpStatusCode.NotFound, "seaweedfs.not-found");
        }

        Assert.Equal(instance.Revision, (await Case.LoadInstanceAsync(instance.Id)).Revision);
    }

    private static string ETag(SeaweedFSService instance) => $"\"{instance.Id}.{instance.Revision}\"";

    private static async Task<string> ReadETagAsync(HttpClient client, string id)
    {
        using var response = await client.GetAsync(Route + id);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response.Headers.ETag!.ToString();
    }

    private static async Task DeleteAsync(HttpClient client, SeaweedFSService instance)
    {
        using var response = await client.DeleteAsync($"{Route}{instance.Id}?expectedRevision={instance.Revision}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task AssertAcceptedAsync(Task<HttpResponseMessage> request, string id)
    {
        using var response = await request;
        var saved = await ReadAsync<JsonElement>(response, HttpStatusCode.Accepted);
        Assert.Equal(id, saved.GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Object, saved.GetProperty("placement").ValueKind);
    }

    private static async Task<JsonElement> AssertProblemAsync(
        Task<HttpResponseMessage> request,
        HttpStatusCode status,
        string code)
    {
        using var response = await request;
        var problem = await ReadAsync<JsonElement>(response, status);
        Assert.Equal(code, problem.GetProperty("code").GetString());
        return problem;
    }
}
