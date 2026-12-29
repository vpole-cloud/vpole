// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Audit.Application;
using System.Net;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using Pole.Features.Backups.Contracts;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.Outbox.Application;
using Pole.Features.Outbox.Application.Delivery;
using Pole.Features.Postgres.Application;
using Pole.Features.Postgres.Application.Endpoints;
using Pole.Features.Postgres.Domain;
using Pole.Features.Postgres.Events;
using Pole.Features.Postgres.Migrations;
using Pole.Features.Postgres.Tests.Integration.Infrastructure;
using Pole.Features.ResourceConnections.Application;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.StorageProfiles.Application.Discovery;
using Pole.Platform.Hosting;
using Xunit;

namespace Pole.Features.Postgres.Tests.Integration;

[Collection(IntegrationTestCollection.Name)]
public sealed class PostgresFeatureHostTests(
    MongoReplicaSetFixture fixture
)
{
    [Fact]
    public async Task StaticFeatureHost_EnforcesTenantAndUsesManagedSecretsWithNameIndexMigration()
    {
        await fixture.ResetDatabaseAsync();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Postgres:SupportedVersions:From"] = "16",
                    ["Postgres:SupportedVersions:To"] = "18",
                })
            .Build();
        await using var host = await FeatureTestHost.StartAsync(
            configuration,
            typeof(PostgresFeatureRegistration).Assembly,
            typeof(PostgresClusterCreatedEvent).Assembly,
            (services, settings) => services.AddPostgresFeature(settings)
                .AddResourceConnectionsFeature()
                .AddAuditFeature(settings),
            endpoints => endpoints.MapPostgresClusterEndpoints(),
            null,
            services =>
            {
                services.AddFeatureMigrations("pole.postgres", typeof(PostgresNameIndexesMigration).Assembly);
                services.AddSingleton<RecordRestoreTargetCreation>((
                    _, _,
                    _) => Task.FromResult(RestoreTargetCreationDecision.OperationUnavailable));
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
        const string route = "/api/v1/postgres/";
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
        using var versions = await client.GetAsync(route + "supported-versions");
        Assert.Equal(HttpStatusCode.OK, versions.StatusCode);
        using var versionsJson = JsonDocument.Parse(await versions.Content.ReadAsStringAsync());
        Assert.Equal(16, versionsJson.RootElement.GetProperty("from").GetInt32());
        Assert.Equal(18, versionsJson.RootElement.GetProperty("to").GetInt32());
        using var invalid = await client.PostAsJsonAsync(route, PostgresTestData.CreateBody("missing-group"));
        Assert.Equal(HttpStatusCode.NotFound, invalid.StatusCode);
        var store = new PostgresTestStore(fixture.Client, fixture.Database);
        await store.StorageProfiles.InsertOneAsync(PostgresTestData.SeedStorageProfile());
        await fixture.Database
            .GetCollection<ComputeProfile>("ComputeProfiles")
            .InsertOneAsync(PostgresTestData.SeedComputeProfile());
        var group = await store.InsertResourceGroupAsync(PostgresTestData.SeedResourceGroup());
        foreach (var refused in new[] { "", "Postgres", "orders/db", new string('a', PostgresName.MaximumLength + 1) })
        {
            using var refusedName = await client.PostAsJsonAsync(
                route,
                PostgresTestData.CreateBody(group.Name, refused));
            Assert.Equal(HttpStatusCode.BadRequest, refusedName.StatusCode);
            using var nameProblem = JsonDocument.Parse(await refusedName.Content.ReadAsStringAsync());
            var error = Assert.Single(nameProblem.RootElement.GetProperty("errors").EnumerateObject());
            Assert.Equal("Name", error.Name);
            Assert.Contains("maximum 30 characters", Assert.Single(error.Value.EnumerateArray()).GetString());
        }

        // Each body is the accepted one below without a value, or with a field that the server does not know.
        foreach (var refused in new object?[]
                 {
                     null,
                     Changed("storage", null),
                     Changed("storage", new { sizeGb = 10, profile = "standard", profileId = "other" }),
                     Changed("placement", new { deploymentTarget = "other" }),
                     Changed("resourceGroupId", group.Id),
                 })
        {
            using var refusedBody = await client.PostAsync(route, refused is null ? null : JsonContent.Create(refused));
            Assert.Equal(HttpStatusCode.BadRequest, refusedBody.StatusCode);
        }

        JsonObject Changed(string field, object? value)
        {
            var body = JsonSerializer.SerializeToNode(
                PostgresTestData.CreateBody(group.Name),
                JsonSerializerOptions.Web)!.AsObject();
            body[field] = JsonSerializer.SerializeToNode(value);
            return body;
        }

        using var created = await client.PostAsJsonAsync(route, PostgresTestData.CreateBody(group.Name));
        Assert.True(created.StatusCode == HttpStatusCode.Accepted, await created.Content.ReadAsStringAsync());
        using var createdBody = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var clusterId = createdBody.RootElement.GetProperty("id").GetString()!;
        const string name = "postgres-main";
        await AssertVersionAsync(1);
        var first = $"\"{clusterId}.1\"";
        using var invalidUpdate = await SendAsync(HttpMethod.Put, name, new { instances = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, invalidUpdate.StatusCode);
        using var byId = await SendAsync(HttpMethod.Put, clusterId, new { instances = 2 });
        Assert.Equal(HttpStatusCode.NotFound, byId.StatusCode);
        // Each body is the accepted one below with a field that the server does not know.
        foreach (var unknown in new object[]
                 {
                     new { expectedRevision = 1, storage = new { sizeGb = 25 } },
                     new { storage = new { sizeGb = 25, profile = "other" } },
                     new { storage = new { sizeGb = 25 }, placement = new { isolationScope = "other" } },
                 })
        {
            using var refusedField = await SendAsync(HttpMethod.Put, name, unknown, first);
            Assert.Equal(HttpStatusCode.BadRequest, refusedField.StatusCode);
        }

        using var withoutBody = await SendAsync(HttpMethod.Put, name, null, first);
        Assert.Equal(HttpStatusCode.BadRequest, withoutBody.StatusCode);
        using var nullBody = await SendAsync(
            HttpMethod.Put,
            name,
            JsonSerializer.SerializeToElement<object?>(null),
            first);
        Assert.Equal(HttpStatusCode.BadRequest, nullBody.StatusCode);
        using var rotationWithoutBody = await SendAsync(HttpMethod.Patch, clusterId + "/password", null);
        Assert.Equal(HttpStatusCode.BadRequest, rotationWithoutBody.StatusCode);
        await AssertVersionAsync(1);
        using var acceptedUpdate = await SendAsync(HttpMethod.Put, name, new { storage = new { sizeGb = 25 } }, first);
        Assert.True(
            acceptedUpdate.StatusCode == HttpStatusCode.Accepted,
            await acceptedUpdate.Content.ReadAsStringAsync());
        await AssertVersionAsync(2);
        using var staleUpdate = await SendAsync(HttpMethod.Put, name, new { storage = new { sizeGb = 30 } }, first);
        await AssertProblemAsync(staleUpdate, HttpStatusCode.PreconditionFailed, "postgres.revision-changed");
        using var unknownProfile = await SendAsync(
            HttpMethod.Put,
            name,
            new { placement = new { computeProfile = "unknown" } });
        await AssertProblemAsync(unknownProfile, HttpStatusCode.UnprocessableEntity, "postgres.reference-unavailable");
        const string eventName = "pole.postgres/v1/postgres-cluster-created";
        var outbox = await fixture.Database
            .GetCollection<BsonDocument>("OutboxMessages")
            .Find(new BsonDocument("EventType", eventName))
            .ToListAsync();
        Assert.Single(outbox);
        var credentials = await fixture.Database
            .GetCollection<BsonDocument>("SecretVersions")
            .Find(new BsonDocument())
            .ToListAsync();
        Assert.Single(credentials);
        Assert.DoesNotContain("postgres-secret", credentials[0].ToJson());
        Assert.DoesNotContain("postgres-secret", outbox[0].ToJson());
        var eventType = host.Services.GetRequiredService<OutboxEventAssemblyCatalog>().GetRequiredEventType(eventName);
        Assert.Equal(AssemblyLoadContext.Default, AssemblyLoadContext.GetLoadContext(eventType.Assembly));
        await host.Services.GetRequiredService<EnsurePendingOutboxEventsRegistered>().InvokeAsync();
        var history = await fixture.Database
            .GetCollection<BsonDocument>("__migrations")
            .Find(new BsonDocument("_id", new BsonRegularExpression("^pole.postgres/")))
            .ToListAsync();
        Assert.Equal(
            ["pole.postgres/6a700003b213917a38c38001", "pole.postgres/6a700056b213917a38c38056"],
            history.Select(item => item["_id"].AsString).Order(StringComparer.Ordinal));
        Assert.Equal(
            0,
            await fixture.Database
                .GetCollection<BsonDocument>("PostgresCredentials")
                .CountDocumentsAsync(new BsonDocument()));
        host.Services.GetRequiredService<TestDeploymentTargetLookup>().RejectNewWorkloads = true;
        using var rejected = await client.PostAsJsonAsync(
            route,
            PostgresTestData.CreateBody(group.Name, "rejected-postgres"));
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Contains("deployment-targets.new-workloads-unavailable", await rejected.Content.ReadAsStringAsync());
        Assert.Equal(1, await store.Postgres.CountDocumentsAsync(new BsonDocument()));
        Assert.Equal(
            1,
            await fixture.Database
                .GetCollection<BsonDocument>("SecretVersions")
                .CountDocumentsAsync(new BsonDocument()));

        using var deletion = await client.GetAsync(route + name + "/deletion");
        Assert.Equal(HttpStatusCode.OK, deletion.StatusCode);
        var connections = await deletion.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, connections.GetProperty("confirmation").ValueKind);
        var second = $"\"{clusterId}.2\"";
        using var unconfirmed = await SendAsync(
            HttpMethod.Delete,
            name + "?confirmedConnections=removed-meanwhile",
            null,
            second);
        await AssertProblemAsync(unconfirmed, HttpStatusCode.Conflict, "postgres.connections-not-confirmed");
        using var deleted = await SendAsync(HttpMethod.Delete, name, null, second);
        Assert.Equal(HttpStatusCode.Accepted, deleted.StatusCode);
        // The accepted deletion is a new version, so only a repeat that does not insist on the old one succeeds.
        using var staleRepeat = await SendAsync(HttpMethod.Delete, name, null, second);
        await AssertProblemAsync(staleRepeat, HttpStatusCode.PreconditionFailed, "postgres.revision-changed");
        foreach (var version in new[] { null, $"\"{clusterId}.3\"" })
        {
            using var repeat = await SendAsync(HttpMethod.Delete, name, null, version);
            Assert.Equal(HttpStatusCode.Accepted, repeat.StatusCode);
        }

        await AssertVersionAsync(3);

        async Task<HttpResponseMessage> SendAsync(
            HttpMethod method,
            string path,
            object? body,
            string? ifMatch = null)
        {
            using var request = new HttpRequestMessage(method, route + path);
            request.Content = body is null ? null : JsonContent.Create(body);
            if (ifMatch is not null)
                Assert.True(request.Headers.TryAddWithoutValidation("If-Match", ifMatch));
            return await client.SendAsync(request);
        }

        static async Task AssertProblemAsync(
            HttpResponseMessage answer,
            HttpStatusCode status,
            string code)
        {
            var text = await answer.Content.ReadAsStringAsync();
            Assert.True(status == answer.StatusCode, text);
            using var refusal = JsonDocument.Parse(text);
            Assert.Equal(code, refusal.RootElement.GetProperty("code").GetString());
        }

        async Task AssertVersionAsync(long revision)
        {
            using var details = await client.GetAsync(route + clusterId);
            Assert.Equal(HttpStatusCode.OK, details.StatusCode);
            Assert.Equal($"\"{clusterId}.{revision}\"", details.Headers.ETag!.ToString());
        }
    }
}
