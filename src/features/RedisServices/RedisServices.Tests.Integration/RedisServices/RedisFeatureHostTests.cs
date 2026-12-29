// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using Pole.Features.Audit.Application;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.Outbox.Application;
using Pole.Features.Outbox.Application.Delivery;
using Pole.Features.RedisServices.Application;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Events;
using Pole.Features.RedisServices.Migrations;
using Pole.Features.RedisServices.Tests.Integration.Infrastructure;
using Pole.Features.ResourceConnections.Application;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.StorageProfiles.Application.Discovery;
using Pole.Platform.Hosting;
using Xunit;

namespace Pole.Features.RedisServices.Tests.Integration.RedisServices;

[Collection(IntegrationTestCollection.Name)]
public sealed class RedisFeatureHostTests(
    MongoReplicaSetFixture fixture
)
{
    [Fact]
    public async Task StaticFeatureHost_EnforcesTenantAndRunsScopedMigration()
    {
        await fixture.ResetDatabaseAsync();
        var configuration = new ConfigurationBuilder().Build();
        await using var host = await FeatureTestHost.StartAsync(
            configuration,
            typeof(RedisServicesFeatureRegistration).Assembly,
            typeof(RedisServiceCreatedEvent).Assembly,
            (services, configuration) => services.AddRedisServicesFeature()
                .AddResourceConnectionsFeature()
                .AddAuditFeature(configuration),
            endpoints => endpoints.MapRedisServiceEndpoints(),
            null,
            services =>
            {
                services.AddFeatureMigrations("pole.redis", typeof(RedisSchemaValidationMigration).Assembly);
                services.AddSingleton(fixture.Client);
                services.AddSingleton(fixture.Database);
                services.AddScoped<EnsureRuntimeCellIngressBaseline>(_ => (request, ct) =>
                    Task.FromResult<EnsureRuntimeCellIngressBaselineOutcome>(new RuntimeCellIngressBaselineReady()));
                services.AddTestDeploymentTargets();
                var storage = new TestStorageDiscoveryService("standard");
                services.AddSingleton<DiscoverKubernetesStorageClasses>(storage.GetStorageClassesAsync);
                services.AddSingleton<DiscoverKubernetesStorageClassNames>(storage.GetStorageClassNamesAsync);
                services.AddSingleton<DiscoverKubernetesPersistentVolumes>(storage.GetPersistentVolumesAsync);
                services.AddSingleton<DiscoverKubernetesPersistentVolumeClaims>(storage.GetPersistentVolumeClaimsAsync);
            });
        await host.SeedTenantAsync();
        using var client = host.GetClient();
        const string route = "/api/v1/redis-services/";
        using var anonymous = await client.GetAsync(route + "?pageNumber=1&pageSize=10");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        client.DefaultRequestHeaders.Add(FeatureTestAuthentication.UserHeader, TestPlatformDefaults.UserId);
        using var missing = await client.GetAsync(route + "?pageNumber=1&pageSize=10");
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        client.DefaultRequestHeaders.Add("X-Pole-Tenant-ID", TestPlatformDefaults.TenantId);
        using var response = await client.GetAsync(route + "?pageNumber=1&pageSize=10");
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using var otherUser = new HttpRequestMessage(HttpMethod.Get, route + "?pageNumber=1&pageSize=10");
        otherUser.Headers.Add(FeatureTestAuthentication.UserHeader, "other-user");
        using var forbidden = await client.SendAsync(otherUser);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        const string absentId = "507f1f77bcf86cd799439012";
        using var missingRedis = await client.GetAsync(route + absentId);
        Assert.Equal(HttpStatusCode.NotFound, missingRedis.StatusCode);
        using var missingDelete = await client.DeleteAsync(route + "absent");
        Assert.Equal(HttpStatusCode.NotFound, missingDelete.StatusCode);
        var store = new RedisTestStore(fixture.Client, fixture.Database);
        await store.StorageProfiles.InsertOneAsync(RedisTestData.SeedStorageProfile());
        await fixture.Database
            .GetCollection<ComputeProfile>("ComputeProfiles")
            .InsertOneAsync(RedisTestData.SeedComputeProfile());
        var group = await store.InsertResourceGroupAsync(RedisTestData.SeedResourceGroup());

        object Creation(string resourceGroup) => new
        {
            name = "redis-main",
            resourceGroup,
            storage = new { sizeGb = 5, profile = RedisTestData.DefaultStorageProfileName },
            tags = Array.Empty<string>(),
        };

        using var hiddenGroup = await client.PostAsJsonAsync(route, Creation("missing"));
        Assert.Equal(HttpStatusCode.NotFound, hiddenGroup.StatusCode);
        // The same creation with one field that the server does not know, such as the cluster, which no request names.
        foreach (var (section, field) in new[]
                     { (null, "deploymentTarget"), ("placement", "deploymentTarget"), ("storage", "size") })
            await AssertUnknownFieldRefusedAsync(
                Creation(group.Name),
                section,
                field,
                body => client.PostAsJsonAsync(route, body));
        Assert.Equal(
            0,
            await fixture.Database.GetCollection<BsonDocument>("RedisServices").CountDocumentsAsync(_ => true));
        using var created = await client.PostAsJsonAsync(route, Creation(group.Name));
        Assert.True(created.StatusCode == HttpStatusCode.Accepted, await created.Content.ReadAsStringAsync());
        var creation = await created.Content.ReadFromJsonAsync<JsonElement>();
        using var details = await client.GetAsync(route + creation.GetProperty("redisId").GetString());
        Assert.Equal(HttpStatusCode.OK, details.StatusCode);
        var metadata = await details.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Active", metadata.GetProperty("lifecycle").GetString());
        Assert.Equal(2, metadata.GetProperty("revision").GetInt64());
        var redisId = creation.GetProperty("redisId").GetString();
        var currentTag = $"\"{redisId}.2\"";
        Assert.Equal(currentTag, details.Headers.ETag!.ToString());
        foreach (var sizeGb in new[] { 2, 10 })
        {
            using var resize = await UpdateAsync(
                currentTag,
                new
                {
                    tags = Array.Empty<string>(),
                    storage = new { sizeGb, profile = RedisTestData.DefaultStorageProfileName }
                });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, resize.StatusCode);
            Assert.Contains("redis-services.storage-resize-unsupported", await resize.Content.ReadAsStringAsync());
        }

        // The test server drops an empty header, which Kestrel passes on; ResourceETagTests covers it.
        foreach (var stale in new[]
                     { $"\"{redisId}.1\"", $"\"{ObjectId.GenerateNewId()}.2\"", "W/" + currentTag, "\"2\"" })
        {
            using var refused = await UpdateAsync(stale, new { tags = new[] { "stale" } });
            Assert.Equal(HttpStatusCode.PreconditionFailed, refused.StatusCode);
            Assert.Contains("redis-services.revision-changed", await refused.Content.ReadAsStringAsync());
        }

        // The values of the creation, so the same body without the extra field is accepted and changes nothing.
        var update = new
        {
            tags = Array.Empty<string>(),
            placement = new { computeProfile = (string?)null },
            storage = new { sizeGb = 5, profile = RedisTestData.DefaultStorageProfileName },
        };
        foreach (var (section, field) in new[] { (null, "name"), ("placement", "isolationScope"), ("storage", "size") })
            await AssertUnknownFieldRefusedAsync(update, section, field, body => UpdateAsync(currentTag, body));
        using var known = await UpdateAsync(currentTag, update);
        Assert.True(known.StatusCode == HttpStatusCode.Accepted, await known.Content.ReadAsStringAsync());

        using var unchanged = await client.GetAsync(route + creation.GetProperty("redisId").GetString());
        var unchangedMetadata = await unchanged.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, unchangedMetadata.GetProperty("revision").GetInt64());
        Assert.Equal(5, unchangedMetadata.GetProperty("spec").GetProperty("storage").GetProperty("sizeGb").GetInt32());

        using var matching = await UpdateAsync(currentTag, new { tags = new[] { "first" } });
        Assert.True(matching.StatusCode == HttpStatusCode.Accepted, await matching.Content.ReadAsStringAsync());
        using var unconditional = await UpdateAsync(null, new { tags = new[] { "second" } });
        Assert.Equal(HttpStatusCode.Accepted, unconditional.StatusCode);
        // Saving the same values keeps the revision, but a stale version is still refused.
        foreach (var (ifMatch, status) in new[]
                 {
                     (null, HttpStatusCode.Accepted), ($"\"{redisId}.4\"", HttpStatusCode.Accepted),
                     (currentTag, HttpStatusCode.PreconditionFailed),
                 })
        {
            using var repeated = await UpdateAsync(ifMatch, new { tags = new[] { "second" } });
            Assert.Equal(status, repeated.StatusCode);
        }

        using var changed = await client.GetAsync(route + creation.GetProperty("redisId").GetString());
        Assert.Equal($"\"{redisId}.4\"", changed.Headers.ETag!.ToString());
        using var byId = await client.PutAsJsonAsync(
            route + creation.GetProperty("redisId").GetString(),
            new { tags = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.NotFound, byId.StatusCode);

        using var deletion = await client.GetAsync(route + "redis-main/deletion");
        Assert.Equal(HttpStatusCode.OK, deletion.StatusCode);
        var confirmation = await deletion.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, confirmation.GetProperty("confirmation").ValueKind);
        foreach (var (ifMatch, query, status, code) in new[]
                 {
                     (currentTag, "", HttpStatusCode.PreconditionFailed, "redis-services.revision-changed"),
                     ($"\"{redisId}.4\"", "?confirmedConnections=removed-meanwhile", HttpStatusCode.Conflict,
                         "redis-services.connections-not-confirmed"),
                 })
        {
            using var refused = await DeleteAsync(ifMatch, query);
            Assert.Equal(status, refused.StatusCode);
            Assert.Contains(code, await refused.Content.ReadAsStringAsync());
        }

        using var deleted = await DeleteAsync($"\"{redisId}.4\"", "");
        Assert.True(deleted.StatusCode == HttpStatusCode.Accepted, await deleted.Content.ReadAsStringAsync());
        using var deletedAgain = await DeleteAsync(null, "");
        Assert.Equal(HttpStatusCode.Accepted, deletedAgain.StatusCode);

        const string eventName = "pole.redis/v1/redis-service-created";
        var outbox = await fixture.Database
            .GetCollection<BsonDocument>("OutboxMessages")
            .Find(new BsonDocument("EventType", eventName))
            .ToListAsync();
        Assert.Single(outbox);
        var eventType = host.Services.GetRequiredService<OutboxEventAssemblyCatalog>().GetRequiredEventType(eventName);
        Assert.Equal(AssemblyLoadContext.Default, AssemblyLoadContext.GetLoadContext(eventType.Assembly));
        await host.Services.GetRequiredService<EnsurePendingOutboxEventsRegistered>().InvokeAsync();
        var history = await fixture.Database
            .GetCollection<BsonDocument>("__migrations")
            .Find(new BsonDocument("_id", new BsonRegularExpression("^pole.redis/")))
            .ToListAsync();
        Assert.Equal(
            ["pole.redis/6a700001b213917a38c38001", "pole.redis/6a700002b213917a38c38001"],
            history.Select(item => item["_id"].AsString).Order(StringComparer.Ordinal));

        static async Task AssertUnknownFieldRefusedAsync(
            object valid,
            string? section,
            string field,
            Func<JsonObject, Task<HttpResponseMessage>> send)
        {
            var body = JsonSerializer.SerializeToNode(valid)!.AsObject();
            var target = section is null ? body : body[section]?.AsObject() ?? [];
            target.Add(field, "unknown");
            if (section is not null && target.Parent is null)
                body[section] = target;
            using var refused = await send(body);
            Assert.True(
                refused.StatusCode == HttpStatusCode.BadRequest,
                $"{section}.{field}: {refused.StatusCode} {await refused.Content.ReadAsStringAsync()}");
        }

        Task<HttpResponseMessage> UpdateAsync(string? ifMatch, object body) => SendAsync(
            HttpMethod.Put,
            ifMatch,
            "",
            JsonContent.Create(body));

        Task<HttpResponseMessage> DeleteAsync(string? ifMatch, string query) =>
            SendAsync(HttpMethod.Delete, ifMatch, query);

        async Task<HttpResponseMessage> SendAsync(
            HttpMethod method,
            string? ifMatch,
            string query,
            HttpContent? content = null)
        {
            using var request = new HttpRequestMessage(method, route + "redis-main" + query);
            request.Content = content;
            if (ifMatch is not null)
                Assert.True(request.Headers.TryAddWithoutValidation("If-Match", ifMatch));
            return await client.SendAsync(request);
        }
    }
}
