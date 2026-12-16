using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Pole.Database;
using Pole.Migrations;
using Pole.Platform.Hosting;
using Pole.Server.Extensions;
using Pole.SkryniaHarness;
using Xunit;
using Xunit.Abstractions;

namespace Pole.Tests.Skrynia;

public sealed class ResourceGroupCrashTests(
    ITestOutputHelper output
)
{
    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    public async Task Http_mutation_is_atomic_across_SIGKILL(string boundary)
    {
        Assert.True(OperatingSystem.IsLinux(), "The selected package and explicit exit-137 proof target Linux.");
        using var files = new ArtifactDirectory("kill-" + boundary);
        output.WriteLine("SQLite and process artifacts: " + files.Path);
        await using var child = new ChildHost(files, boundary);
        var ready = await child.WaitForSignal<ReadySignal>("ready.json");
        Assert.Equal(child.Id, ready.ProcessId);
        using var catalog = new ServiceCollection()
            .AddMigrations(PolePlatform.MigrationAssemblies).AddServiceMigrations().BuildServiceProvider();
        var expectedIds = catalog.GetServices<IMigration>().Select(ProductionMigrationTests.DurableId).ToArray();
        Assert.NotEmpty(expectedIds);
        Assert.Equal(expectedIds.Length, ready.MigrationCount);
        var initialLedger = BsonSerializer.Deserialize<BsonArray>(ready.LedgerJson);
        Assert.Equal(expectedIds.Length, initialLedger.Count);
        Assert.True(expectedIds.ToHashSet().SetEquals(initialLedger.Select(row => row["_id"])));
        var correlation = "skrynia-" + boundary + "-" + Guid.NewGuid().ToString("N");
        var traceId = ActivityTraceId.CreateRandom().ToHexString();
        using var client = new HttpClient { BaseAddress = new Uri(ready.Address), Timeout = Timeout.InfiniteTimeSpan };
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var request = CreateRequest(
            HttpMethod.Post,
            "/api/v1/resource-groups/",
            HarnessComposition.TenantId,
            correlation,
            traceId);
        request.Content = JsonContent.Create(
            new { name = "crash-group", description = "process kill proof", tags = new[] { "persistence" } });
        var post = client.SendAsync(request, cancellation.Token);
        var staged = await child.WaitForSignal<StagedSignal>("staged.json");
        Assert.Equal(child.Id, staged.ProcessId);
        Assert.Equal(HarnessComposition.TenantId, staged.TenantId);
        Assert.True(ObjectId.TryParse(staged.GroupId, out _));
        Assert.True(ObjectId.TryParse(staged.ScopeId, out _));
        Assert.True(ObjectId.TryParse(staged.OutboxId, out _));
        Assert.False(child.HasExited);
        if (boundary == "before")
            Assert.False(post.IsCompleted);
        else
        {
            using var response = await post;
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(staged.GroupId, body.RootElement.GetProperty("id").GetString());
            Assert.Equal(staged.ScopeId, body.RootElement.GetProperty("defaultIsolationScopeId").GetString());
            Assert.Equal(correlation, response.Headers.GetValues("X-Correlation-ID").Single());
            Assert.Equal(traceId, response.Headers.GetValues("X-Trace-ID").Single());
        }

        Assert.Equal(137, await child.KillAsync());
        if (boundary == "before")
            await Assert.ThrowsAsync<HttpRequestException>(async () =>
            {
                using var response = await post;
            });
        using var services = new ServiceCollection().AddHarness(files.DatabasePath, HarnessComposition.Configuration())
            .BuildServiceProvider(validateScopes: true);
        var database = services.GetRequiredService<IMongoDatabase>();
        if (boundary == "before")
            await ResourceGroupPersistenceAssertions.Empty(database);
        else
        {
            foreach (var name in new[] { "ResourceGroups", "IsolationScopes", "OutboxMessages" })
                Assert.Equal(
                    1,
                    await database.GetCollection<BsonDocument>(name)
                        .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
            await ResourceGroupPersistenceAssertions.Linked(database, staged, correlation, traceId);
        }

        var baseline = BsonSerializer.Deserialize<BsonArray>(ready.LedgerJson)
            .Select(value => value.AsBsonDocument)
            .OrderBy(row => row["_id"].BsonType)
            .ThenBy(row => row["_id"].ToString(), StringComparer.Ordinal)
            .ToList();
        Assert.Equal(baseline, await ProductionMigrationTests.Ledger(database));
        await services.GetRequiredService<MigrationRunner>().RunMigrations();
        Assert.Equal(baseline, await ProductionMigrationTests.Ledger(database));
        output.WriteLine(
            $"SIGKILL exit137; linked durable documents: {(boundary == "before" ? 0 : 3)}; ledger: {baseline.Count} unchanged rows");
    }

    internal static HttpRequestMessage CreateRequest(
        HttpMethod method,
        string path,
        string tenantId,
        string correlation,
        string traceId)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-Test-User", HarnessComposition.UserId);
        request.Headers.Add("X-Pole-Tenant-ID", tenantId);
        request.Headers.Add("X-Correlation-ID", correlation);
        request.Headers.Add("traceparent", $"00-{traceId}-{ActivitySpanId.CreateRandom().ToHexString()}-01");
        return request;
    }
}
