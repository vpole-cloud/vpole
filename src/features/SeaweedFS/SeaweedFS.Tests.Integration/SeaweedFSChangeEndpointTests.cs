// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.SeaweedFS.Application.Endpoints.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.SeaweedFS.Tests.Integration.Infrastructure;
using Xunit;
using static Pole.Features.SeaweedFS.Tests.Integration.Infrastructure.SeaweedFSTestCase;

namespace Pole.Features.SeaweedFS.Tests.Integration;

/// <summary>The change, the deletion and the restore by name, from HTTP to the stored instance.</summary>
[Collection(SeaweedFSCollection.Name)]
public sealed class SeaweedFSChangeEndpointTests(
    SeaweedFSHostFixture fixture
) : SeaweedFSHostTestBase(fixture)
{
    private const string Name = "seaweedfs-main";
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
                     $"\"{instance.Id}.{instance.Revision + 1}\"",
                     $"\"{ObjectId.GenerateNewId()}.{instance.Revision}\"",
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
        Assert.Equal(2, await Case.CountChangesAsync());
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
        Assert.Equal(1, await Case.CountChangesAsync());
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
                     ("storage.sizeGb", new
                     {
                         tags = Tags(),
                         storage = new { sizeGb = size + 1, profile = SeaweedFSTestData.StorageProfileName }
                     }),
                     ("storage.profile", new { tags = Tags(), storage = new { sizeGb = size, profile = "missing" } }),
                     ("storage.profile",
                         new { tags = Tags(), storage = new { sizeGb = size, profile = "Not a name" } }),
                     ("placement.computeProfile",
                         new { tags = Tags(), placement = new { computeProfile = "missing" } }),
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
    public async Task An_unknown_field_refuses_a_creation_or_a_change_that_is_valid_without_it()
    {
        using var client = Case.CreateClient();
        var storage = new { sizeGb = 5, profile = SeaweedFSTestData.StorageProfileName };
        var creation = JsonSerializer.SerializeToNode(
            new
            {
                name = Name,
                resourceGroup = Case.Group.Name,
                mode = "SingleNode",
                storage,
                tags = Array.Empty<string>(),
                placement = new { computeProfile = SeaweedFSTestData.ComputeProfileName },
                metadata = new { },
            })!.AsObject();
        var before = await Case.CountCreatedDocumentsAsync();
        await AssertUnknownFieldsRefusedAsync(creation, body => client.PostAsJsonAsync(Route, body));
        Assert.Equal(before, await Case.CountCreatedDocumentsAsync());
        using var created = await client.PostAsJsonAsync(Route, creation);
        var id = (await ReadAsync<CreateSeaweedFSServiceResponse>(created, HttpStatusCode.Accepted)).SeaweedFSId;

        var instance = await Case.LoadInstanceAsync(id);
        var change = JsonSerializer.SerializeToNode(
            new
            {
                tags = new[] { "blue" },
                storage,
                placement = new { computeProfile = SeaweedFSTestData.ComputeProfileName },
                metadata = new { },
            })!.AsObject();
        await AssertUnknownFieldsRefusedAsync(change, body => ChangeAsync(client, Name, body));
        Assert.Equal(instance.Revision, (await Case.LoadInstanceAsync(id)).Revision);
        Assert.Equal(0, await Case.CountChangesAsync());
        await AssertAcceptedAsync(ChangeAsync(client, Name, change), id);
    }

    /// <summary>Sends the body with a field that no request has, once at the top and once in each object of it.</summary>
    private static async Task AssertUnknownFieldsRefusedAsync(
        JsonObject valid,
        Func<JsonObject, Task<HttpResponseMessage>> send)
    {
        var sections = valid.Where(item => item.Value is JsonObject).Select(item => item.Key).ToArray();
        Assert.Equal(["storage", "placement", "metadata"], sections);
        foreach (var section in sections.Prepend(null))
        {
            var body = valid.DeepClone().AsObject();
            (section is null ? body : body[section]!.AsObject()).Add("deploymentTarget", "unknown");
            using var refused = await send(body);
            Assert.Equal((section, HttpStatusCode.BadRequest), (section, refused.StatusCode));
        }
    }

    [Fact]
    public async Task A_restore_brings_a_deleted_instance_back_until_its_deadline()
    {
        var instance = await Case.SeedInstanceAsync();
        using var client = Case.CreateClient();
        await AssertProblemAsync(RestoreAsync(client, Name), HttpStatusCode.Conflict, "seaweedfs.restore-unavailable");

        await AssertAcceptedAsync(DeleteAsync(client, Name), instance.Id);
        var deleting = await Case.LoadInstanceAsync(instance.Id);
        await AssertProblemAsync(
            ChangeAsync(client, Name, Blue),
            HttpStatusCode.Conflict,
            "seaweedfs.update-unavailable");
        await AssertProblemAsync(
            RestoreAsync(client, Name, ETag(instance)),
            HttpStatusCode.PreconditionFailed,
            "seaweedfs.revision-changed");
        await AssertAcceptedAsync(RestoreAsync(client, Name, ETag(deleting)), instance.Id);
        var restored = await Case.LoadInstanceAsync(instance.Id);
        Assert.IsType<ActiveSeaweedFSLifecycle>(restored.Lifecycle);
        Assert.Equal(deleting.Revision + 1, restored.Revision);
        Assert.Equal(instance.QuotaCharge, restored.QuotaCharge);
        Assert.Equal(2, await Case.CountChangesAsync());

        await AssertAcceptedAsync(DeleteAsync(client, Name, ETag(restored)), instance.Id);
        Clock.Now = Clock.Now.AddSeconds(1);
        await AssertProblemAsync(RestoreAsync(client, Name), HttpStatusCode.Conflict, "seaweedfs.restore-unavailable");
        Assert.IsType<DeletingSeaweedFSLifecycle>((await Case.LoadInstanceAsync(instance.Id)).Lifecycle);
    }

    [Fact]
    public async Task An_erasure_ends_the_restore_time_and_a_repeat_changes_nothing()
    {
        var instance = await Case.SeedInstanceAsync();
        using var client = Case.CreateClient();
        await AssertProblemAsync(EraseAsync(client, Name), HttpStatusCode.Conflict, "seaweedfs.erase-unavailable");
        await AssertAcceptedAsync(DeleteAsync(client, Name), instance.Id);
        var deleting = await Case.LoadInstanceAsync(instance.Id);
        var requested = Assert.IsType<DeletingSeaweedFSLifecycle>(deleting.Lifecycle).RequestedAtUtc;
        Clock.Now = Clock.Now.AddMilliseconds(500);
        await AssertProblemAsync(
            EraseAsync(client, Name, ETag(instance)),
            HttpStatusCode.PreconditionFailed,
            "seaweedfs.revision-changed");
        Assert.Equal(deleting.Lifecycle, (await Case.LoadInstanceAsync(instance.Id)).Lifecycle);

        await AssertAcceptedAsync(EraseAsync(client, Name, ETag(deleting)), instance.Id);

        var erased = await Case.LoadInstanceAsync(instance.Id);
        var lifecycle = Assert.IsType<DeletingSeaweedFSLifecycle>(erased.Lifecycle);
        Assert.Equal(requested, lifecycle.RequestedAtUtc);
        Assert.Equal(Clock.Now.UtcDateTime, lifecycle.DeletionDeadlineUtc, TimeSpan.FromMilliseconds(1));
        Assert.Equal((deleting.Revision + 1, instance.QuotaCharge), (erased.Revision, erased.QuotaCharge));
        var (changes, records) = (await Case.CountChangesAsync(), (await Case.AuditRecordsAsync()).Count);

        Clock.Now = Clock.Now.AddMilliseconds(100);
        await AssertAcceptedAsync(EraseAsync(client, Name), instance.Id);
        await AssertAcceptedAsync(EraseAsync(client, Name, ETag(erased)), instance.Id);
        await AssertProblemAsync(
            EraseAsync(client, Name, ETag(deleting)),
            HttpStatusCode.PreconditionFailed,
            "seaweedfs.revision-changed");
        await AssertProblemAsync(RestoreAsync(client, Name), HttpStatusCode.Conflict, "seaweedfs.restore-unavailable");

        var repeated = await Case.LoadInstanceAsync(instance.Id);
        Assert.Equal((erased.Revision, erased.Lifecycle), (repeated.Revision, repeated.Lifecycle));
        Assert.Equal(changes, await Case.CountChangesAsync());
        Assert.Equal(records, (await Case.AuditRecordsAsync()).Count);
    }

    /// <summary>A page that shows the first deletion must not erase the instance after somebody restored it.</summary>
    [Fact]
    public async Task An_erasure_of_an_earlier_deletion_is_refused()
    {
        var instance = await Case.SeedInstanceAsync();
        using var client = Case.CreateClient();
        await AssertAcceptedAsync(DeleteAsync(client, Name), instance.Id);
        var first = ETag(await Case.LoadInstanceAsync(instance.Id));
        await AssertAcceptedAsync(RestoreAsync(client, Name), instance.Id);
        await AssertProblemAsync(
            EraseAsync(client, Name, first),
            HttpStatusCode.PreconditionFailed,
            "seaweedfs.revision-changed");
        await AssertAcceptedAsync(DeleteAsync(client, Name), instance.Id);
        var second = await Case.LoadInstanceAsync(instance.Id);

        await AssertProblemAsync(
            EraseAsync(client, Name, first),
            HttpStatusCode.PreconditionFailed,
            "seaweedfs.revision-changed");

        var current = await Case.LoadInstanceAsync(instance.Id);
        Assert.Equal((second.Revision, second.Lifecycle), (current.Revision, current.Lifecycle));
    }

    [Fact]
    public async Task A_repeated_deletion_answers_like_the_first_and_keeps_the_deadline()
    {
        var instance = await Case.SeedInstanceAsync();
        using var client = Case.CreateClient();
        await AssertAcceptedAsync(DeleteAsync(client, Name, ETag(instance)), instance.Id);
        var deleting = await Case.LoadInstanceAsync(instance.Id);
        // BSON dates keep milliseconds.
        Assert.Equal(
            Clock.Now.UtcDateTime.AddSeconds(1),
            Assert.IsType<DeletingSeaweedFSLifecycle>(deleting.Lifecycle).DeletionDeadlineUtc,
            TimeSpan.FromMilliseconds(1));
        var records = (await Case.AuditRecordsAsync()).Count;

        Clock.Now = Clock.Now.AddMilliseconds(500);
        await AssertAcceptedAsync(DeleteAsync(client, Name), instance.Id);
        await AssertAcceptedAsync(DeleteAsync(client, Name, ETag(deleting)), instance.Id);
        await AssertProblemAsync(
            DeleteAsync(client, Name, ETag(instance)),
            HttpStatusCode.PreconditionFailed,
            "seaweedfs.revision-changed");

        var repeated = await Case.LoadInstanceAsync(instance.Id);
        Assert.Equal((deleting.Revision, deleting.Lifecycle), (repeated.Revision, repeated.Lifecycle));
        Assert.Equal(1, await Case.CountChangesAsync());
        Assert.Equal(records, (await Case.AuditRecordsAsync()).Count);
    }

    [Theory]
    [InlineData("ResourceDeployments", "resource-deployments.placement-unavailable")]
    [InlineData("ResourceRegistrations", "seaweedfs.concurrent-change")]
    public async Task A_deletion_needs_the_placement_and_the_registration(string collection, string code)
    {
        var instance = await Case.SeedInstanceAsync();
        using var client = Case.CreateClient();
        var records = (await Case.AuditRecordsAsync()).Count;
        Assert.Equal(
            1,
            (await Case.Collection<BsonDocument>(collection)
                .DeleteOneAsync(
                    new BsonDocument(
                        "ResourceId",
                        // One collection stores the ID as text and the other as an ObjectId.
                        new BsonDocument("$in", new BsonArray { instance.Id, ObjectId.Parse(instance.Id) }))))
            .DeletedCount);

        await AssertProblemAsync(DeleteAsync(client, Name), HttpStatusCode.Conflict, code);

        var stored = await Case.LoadInstanceAsync(instance.Id);
        Assert.Equal(instance.Revision, stored.Revision);
        Assert.IsType<ActiveSeaweedFSLifecycle>(stored.Lifecycle);
        Assert.Equal(0, await Case.CountChangesAsync());
        Assert.Equal(records, (await Case.AuditRecordsAsync()).Count);
    }

    /// <summary>
    ///     A source can be detached while its instance is still prepared. Starting it is recorded, also with the same tags.
    /// </summary>
    [Fact]
    public async Task Starting_a_prepared_instance_with_its_own_tags_is_recorded()
    {
        var instance = await Case.SeedInstanceAsync();
        await Case.Instances.ReplaceOneAsync(
            item => item.Id == instance.Id,
            instance with { Lifecycle = new PreparedSeaweedFSLifecycle() });
        using var client = Case.CreateClient();

        await AssertAcceptedAsync(ChangeAsync(client, Name, new { tags = instance.Tags }), instance.Id);
        await AssertAcceptedAsync(ChangeAsync(client, Name, new { tags = instance.Tags }), instance.Id);

        Assert.IsType<ActiveSeaweedFSLifecycle>((await Case.LoadInstanceAsync(instance.Id)).Lifecycle);
        var record = Assert.Single(await Case.AuditRecordsAsync(), item => item.ActionId == "pole/seaweedfs.updated");
        Assert.Empty(record.Changes);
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
            await AssertProblemAsync(EraseAsync(client, name), HttpStatusCode.NotFound, "seaweedfs.not-found");
            await AssertProblemAsync(DeleteAsync(client, name), HttpStatusCode.NotFound, "seaweedfs.not-found");
            await AssertProblemAsync(
                client.GetAsync(Route + name + "/deletion"),
                HttpStatusCode.NotFound,
                "seaweedfs.not-found");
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
