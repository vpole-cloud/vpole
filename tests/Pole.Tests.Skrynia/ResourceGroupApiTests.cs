using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Outbox.Application;
using Pole.SkryniaHarness;
using Xunit;
using Xunit.Abstractions;

namespace Pole.Tests.Skrynia;

public sealed class ResourceGroupApiTests(
    ITestOutputHelper output
)
{
    [Fact]
    public async Task Production_HTTP_preserves_tenant_isolation_without_extra_events()
    {
        using var files = new ArtifactDirectory("http-isolation");
        output.WriteLine("SQLite and HTTP artifacts: " + files.Path);
        await using var app
            = await HarnessHttpHost.StartAsync(new HarnessHostOptions(files.DatabasePath, files.Path, false));
        Assert.Null(app.Services.GetRequiredService<OutboxSettings>().ProcessingTriggerInterval);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var first = await Post(HarnessComposition.TenantId, "same-name");
        var other = await Post(HarnessComposition.OtherTenantId, "same-name");
        Assert.NotEqual(first, other);
        await AssertTenantReads(client, first);
        using (var invalid = ResourceGroupCrashTests.CreateRequest(
                   HttpMethod.Post,
                   "/api/v1/resource-groups/",
                   "invalid",
                   "invalid-tenant",
                   ActivityTraceId.CreateRandom().ToHexString()))
        {
            invalid.Content = JsonContent.Create(
                new { name = "no-mutation", description = "invalid tenant", tags = Array.Empty<string>() });
            using var response = await client.SendAsync(invalid);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        var database = app.Services.GetRequiredService<IMongoDatabase>();
        foreach (var name in Collections)
            Assert.Equal(
                2,
                await database.GetCollection<BsonDocument>(name)
                    .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
        await app.StopAsync();

        async Task<string> Post(string tenant, string name)
        {
            var traceId = ActivityTraceId.CreateRandom().ToHexString();
            var correlation = "http-" + Guid.NewGuid().ToString("N");
            using var request = ResourceGroupCrashTests.CreateRequest(
                HttpMethod.Post,
                "/api/v1/resource-groups/",
                tenant,
                correlation,
                traceId);
            request.Content
                = JsonContent.Create(new { name, description = "tenant proof", tags = new[] { "persistence" } });
            using var response = await client.SendAsync(request);
            var content = await response.Content.ReadAsStringAsync();
            Assert.True(
                response.StatusCode == HttpStatusCode.Created,
                $"Expected Created; got {response.StatusCode}: {content}");
            var staged = JsonSerializer.Deserialize<StagedSignal>(
                await File.ReadAllTextAsync(Path.Combine(files.Path, "staged.json")))!;
            Assert.Equal(tenant, staged.TenantId);
            await ResourceGroupPersistenceAssertions.Linked(
                app.Services.GetRequiredService<IMongoDatabase>(),
                staged,
                correlation,
                traceId);
            return JsonDocument.Parse(content).RootElement.GetProperty("id").GetString()!;
        }
    }

    [Fact]
    public async Task Case_insensitive_duplicate_returns_409_and_preserves_all_three_original_documents()
    {
        using var files = new ArtifactDirectory("http-duplicate");
        output.WriteLine("SQLite and duplicate-regression artifacts: " + files.Path);
        await using var app
            = await HarnessHttpHost.StartAsync(new HarnessHostOptions(files.DatabasePath, files.Path, false));
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var traceId = ActivityTraceId.CreateRandom().ToHexString();
        var correlation = "duplicate-original-" + Guid.NewGuid().ToString("N");
        using (var original = ResourceGroupCrashTests.CreateRequest(
                   HttpMethod.Post,
                   "/api/v1/resource-groups/",
                   HarnessComposition.TenantId,
                   correlation,
                   traceId))
        {
            original.Content = JsonContent.Create(
                new { name = "same-name", description = "original", tags = Array.Empty<string>() });
            using var response = await client.SendAsync(original);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        var staged = JsonSerializer.Deserialize<StagedSignal>(
            await File.ReadAllTextAsync(Path.Combine(files.Path, "staged.json")))!;
        var database = app.Services.GetRequiredService<IMongoDatabase>();
        var baseline = new Dictionary<string, BsonDocument>();
        foreach (var name in Collections)
            baseline[name] = Assert.Single(
                await database.GetCollection<BsonDocument>(name)
                    .Find(FilterDefinition<BsonDocument>.Empty)
                    .ToListAsync());
        await AssertTenantReads(client, staged.GroupId);
        using var duplicate = ResourceGroupCrashTests.CreateRequest(
            HttpMethod.Post,
            "/api/v1/resource-groups/",
            HarnessComposition.TenantId,
            "duplicate-conflict",
            ActivityTraceId.CreateRandom().ToHexString());
        duplicate.Content = JsonContent.Create(
            new { name = "SAME-NAME", description = "must not persist", tags = Array.Empty<string>() });
        using var conflict = await client.SendAsync(duplicate);
        // Inspect state and tenant authority before asserting the known-red .3 status
        // contract, so the failure retains independent rollback/no-extra-event evidence.
        foreach (var name in Collections)
        {
            var rows = await database.GetCollection<BsonDocument>(name)
                .Find(FilterDefinition<BsonDocument>.Empty)
                .ToListAsync();
            Assert.Equal(baseline[name], Assert.Single(rows));
        }

        await ResourceGroupPersistenceAssertions.Linked(database, staged, correlation, traceId);
        await AssertTenantReads(client, staged.GroupId);
        output.WriteLine(
            $"Conflict response {(int)conflict.StatusCode}; original group/scope/outbox unchanged, one each; tenant reads remain 200/404.");
        await app.StopAsync();
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
    }

    private static string[] Collections => ["ResourceGroups", "IsolationScopes", "OutboxMessages"];

    private static async Task AssertTenantReads(HttpClient client, string groupId)
    {
        using (var own = ResourceGroupCrashTests.CreateRequest(
                   HttpMethod.Get,
                   "/api/v1/resource-groups/" + groupId,
                   HarnessComposition.TenantId,
                   "own-read",
                   ActivityTraceId.CreateRandom().ToHexString()))
        using (var response = await client.SendAsync(own))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using (var foreign = ResourceGroupCrashTests.CreateRequest(
                   HttpMethod.Get,
                   "/api/v1/resource-groups/" + groupId,
                   HarnessComposition.OtherTenantId,
                   "foreign-read",
                   ActivityTraceId.CreateRandom().ToHexString()))
        using (var response = await client.SendAsync(foreign))
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
