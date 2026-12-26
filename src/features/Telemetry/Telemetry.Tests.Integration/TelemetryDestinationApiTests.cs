// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Audit.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Telemetry.Application;
using Pole.Features.Telemetry.Application.Common;
using Pole.Features.Telemetry.Domain;
using Pole.Features.Telemetry.Events;
using Pole.Testing;
using Xunit;
using static Pole.Features.Telemetry.Tests.Integration.TelemetryTestSetup;

namespace Pole.Features.Telemetry.Tests.Integration;

[Collection(TelemetryMongoCollection.Collection)]
public sealed class TelemetryDestinationApiTests(
    MongoReplicaSetFixture mongo
) : IAsyncLifetime
{
    private readonly TelemetryTestSetup setup = new(mongo);

    public Task InitializeAsync() => mongo.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Creation_registers_the_resource_grants_only_its_keys_and_stores_event_and_audit()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        using var response = await client.PostAsJsonAsync(
            Route,
            Body(
                placement,
                Settings(
                    placement.SecretId,
                    tls: new { mode = "CustomCa", certificate = new { secretId = placement.SecretId, key = "ca" } })));

        var json = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, json);
        Assert.DoesNotContain(SecretValue, json);
        var id = JsonDocument.Parse(json).RootElement.GetProperty("id").GetString()!;
        Assert.Equal($"{Route}/{id}", response.Headers.Location!.ToString());
        // Mongo stores milliseconds, so only the timestamps of the first response are more precise.
        var stored = await client.GetFromJsonAsync<JsonElement>($"{Route}/{id}");
        Assert.True(
            JsonElement.DeepEquals(
                JsonDocument.Parse(json).RootElement.GetProperty("settings"),
                stored.GetProperty("settings")));
        Assert.Equal("traces", stored.GetProperty("name").GetString());

        Assert.True(await CanReadAsync(host, placement, id, placement.SecretId, "token", "ca"));
        Assert.False(await CanReadAsync(host, placement, id, placement.SecretId, "other"));
        await using var scope = host.Services.CreateAsyncScope();
        Assert.NotNull(
            await scope.ServiceProvider.GetRequiredService<LoadRegisteredResource>()(
                new(TestPlatformDefaults.TenantId, TelemetryResourceTypes.Destination, id),
                default));

        var changed = Assert.Single(await setup.EventsAsync());
        Assert.Equal(TestPlatformDefaults.TenantId, changed.TenantId);
        Assert.Contains("\"Created\"", changed.PayloadJson);
        Assert.DoesNotContain(placement.SecretId, changed.PayloadJson);

        var record = Assert.Single(await setup.AuditAsync());
        Assert.Equal("pole/telemetry-destination.created", record.ActionId);
        Assert.Equal(
            new UserAuditActorRecord(TestPlatformDefaults.UserId, TestPlatformDefaults.UserEmail),
            record.Actor);
        var audit = record.ToJson();
        Assert.Contains("https://otlp.example", audit);
        Assert.Contains("tls.certificate", audit);
        Assert.DoesNotContain(placement.SecretId, audit);
        Assert.DoesNotContain(SecretValue, audit);
    }

    [Fact]
    public async Task Changed_keys_and_secrets_move_the_grants_in_the_same_update()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var second = await SecretAsync(client, placement.GroupId, placement.ScopeId, "second");
        var destination = await CreateAsync(client, placement, Settings(placement.SecretId));

        var otherKey = await UpdateAsync(client, destination.Id, 1, Settings(placement.SecretId, "other"));
        Assert.Equal(2, otherKey.Revision);
        Assert.True(await CanReadAsync(host, placement, destination.Id, placement.SecretId, "other"));
        Assert.False(await CanReadAsync(host, placement, destination.Id, placement.SecretId, "token"));

        await UpdateAsync(client, destination.Id, 2, Settings(second));
        Assert.True(await CanReadAsync(host, placement, destination.Id, second, "token"));
        Assert.False(await CanReadAsync(host, placement, destination.Id, placement.SecretId, "other"));

        await UpdateAsync(client, destination.Id, 3, Settings(null));
        Assert.False(await CanReadAsync(host, placement, destination.Id, second, "token"));

        Assert.Equal(4, (await setup.EventsAsync()).Count);
        Assert.Equal(
            ["created", "updated", "updated", "updated"],
            (await setup.AuditAsync()).Select(record => record.ActionId.Split('.')[^1]));
    }

    [Fact]
    public async Task Repeated_settings_keep_revision_event_and_audit_and_restore_a_detached_grant()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var settings = Settings(placement.SecretId);
        var destination = await CreateAsync(client, placement, settings);
        await mongo.Database
            .GetCollection<BsonDocument>("Secrets")
            .UpdateManyAsync(new BsonDocument(), Builders<BsonDocument>.Update.Set("Bindings", new BsonArray()));
        Assert.False(await CanReadAsync(host, placement, destination.Id, placement.SecretId, "token"));
        var before = await setup.Destinations.Find(_ => true).SingleAsync();

        var repeated = await UpdateAsync(client, destination.Id, 1, settings);

        Assert.Equal(1, repeated.Revision);
        // The restored grant advances the fence, so a concurrent change of the settings cannot leave it behind.
        Assert.Equal(
            before with { ReferenceFence = before.ReferenceFence + 1 },
            await setup.Destinations.Find(_ => true).SingleAsync());
        Assert.True(await CanReadAsync(host, placement, destination.Id, placement.SecretId, "token"));
        Assert.Single(await setup.EventsAsync());
        Assert.Single(await setup.AuditAsync());
    }

    [Fact]
    public async Task Concurrent_updates_of_one_revision_have_one_winner()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var destination = await CreateAsync(client, placement, Settings(placement.SecretId));

        var responses = await Task.WhenAll(
            Enumerable.Range(0, 4)
                .Select(index => client.PutAsJsonAsync(
                    $"{Route}/{destination.Id}",
                    new
                    {
                        expectedRevision = 1,
                        settings = Settings(placement.SecretId, endpoint: $"https://otlp-{index}.example"),
                    })));

        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK);
        Assert.Equal(3, responses.Count(response => response.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(2, (await setup.Destinations.Find(_ => true).SingleAsync()).Revision);
        Assert.Equal(2, (await setup.EventsAsync()).Count);
        foreach (var response in responses)
            response.Dispose();
    }

    [Fact]
    public async Task Deletion_needs_the_current_revision_and_removes_document_and_registration()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var destination = await CreateAsync(client, placement, Settings(placement.SecretId));

        using var stale = await client.DeleteAsync($"{Route}/{destination.Id}?expectedRevision=2");
        await AssertProblemAsync(stale, HttpStatusCode.Conflict, "telemetry.destination-revision-conflict");
        using var deleted = await client.DeleteAsync($"{Route}/{destination.Id}?expectedRevision=1");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var repeated = await client.DeleteAsync($"{Route}/{destination.Id}?expectedRevision=1");
        await AssertProblemAsync(repeated, HttpStatusCode.NotFound, "telemetry.destination-not-found");

        await using var scope = host.Services.CreateAsyncScope();
        Assert.Null(
            await scope.ServiceProvider.GetRequiredService<LoadRegisteredResource>()(
                new(TestPlatformDefaults.TenantId, TelemetryResourceTypes.Destination, destination.Id),
                default));
        Assert.Contains("\"Deleted\"", (await setup.EventsAsync())[^1].PayloadJson);
        Assert.Equal("pole/telemetry-destination.deleted", (await setup.AuditAsync())[^1].ActionId);
    }

    [Theory]
    [InlineData(TelemetryDestinationChange.Created)]
    [InlineData(TelemetryDestinationChange.SettingsChanged)]
    [InlineData(TelemetryDestinationChange.Deleted)]
    public async Task An_outbox_failure_rolls_back_every_part_of_the_mutation(TelemetryDestinationChange failed)
    {
        await using var host = await setup.StartAsync(change => change == failed);
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        if (failed == TelemetryDestinationChange.Created)
        {
            await AssertInjectedFailureAsync(() => client.PostAsJsonAsync(
                Route,
                Body(placement, Settings(placement.SecretId))));
            Assert.Equal(0, await setup.Destinations.CountDocumentsAsync(_ => true));
            Assert.Empty(await setup.EventsAsync());
            Assert.Empty(await setup.AuditAsync());
            var secret = await mongo.Database.GetCollection<BsonDocument>("Secrets").Find(_ => true).SingleAsync();
            Assert.Empty(secret["Bindings"].AsBsonArray);
            return;
        }

        var destination = await CreateAsync(client, placement, Settings(placement.SecretId));
        var before = await setup.Destinations.Find(_ => true).SingleAsync();
        await AssertInjectedFailureAsync(() => failed == TelemetryDestinationChange.Deleted
            ? client.DeleteAsync($"{Route}/{destination.Id}?expectedRevision=1")
            : client.PutAsJsonAsync(
                $"{Route}/{destination.Id}",
                new { expectedRevision = 1, settings = Settings(placement.SecretId, "other") }));

        Assert.Equal(before, await setup.Destinations.Find(_ => true).SingleAsync());
        Assert.True(await CanReadAsync(host, placement, destination.Id, placement.SecretId, "token"));
        Assert.Single(await setup.EventsAsync());
        Assert.Single(await setup.AuditAsync());
    }

    [Fact]
    public async Task A_duplicate_name_or_missing_key_leaves_no_grant_or_document()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        await CreateAsync(client, placement, Settings(null));

        using var duplicate = await client.PostAsJsonAsync(Route, Body(placement, Settings(placement.SecretId)));
        await AssertProblemAsync(duplicate, HttpStatusCode.Conflict, "telemetry.destination-name-exists");
        using var missingKey = await client.PostAsJsonAsync(
            Route,
            Body(placement, Settings(placement.SecretId, "absent"), "metrics"));
        await AssertProblemAsync(
            missingKey,
            HttpStatusCode.UnprocessableEntity,
            "telemetry.destination-secret-unavailable");

        Assert.Equal(1, await setup.Destinations.CountDocumentsAsync(_ => true));
        var secret = await mongo.Database.GetCollection<BsonDocument>("Secrets").Find(_ => true).SingleAsync();
        Assert.Empty(secret["Bindings"].AsBsonArray);
    }

    [Fact]
    public async Task A_grant_that_Git_owns_is_not_released_and_the_update_changes_nothing()
    {
        await using var host = await setup.StartAsync(gitOwns: kind => kind == "SecretBinding");
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var destination = await CreateAsync(client, placement, Settings(placement.SecretId));
        var before = await setup.Destinations.Find(_ => true).SingleAsync();

        using var refused = await client.PutAsJsonAsync(
            $"{Route}/{destination.Id}",
            new { expectedRevision = 1, settings = Settings(placement.SecretId, "other") });
        await AssertProblemAsync(
            refused,
            HttpStatusCode.UnprocessableEntity,
            "telemetry.destination-secret-unavailable");

        Assert.Equal(before, await setup.Destinations.Find(_ => true).SingleAsync());
        Assert.True(await CanReadAsync(host, placement, destination.Id, placement.SecretId, "token"));
        Assert.Single(await setup.EventsAsync());
    }

    [Fact]
    public async Task A_destination_that_Git_manages_cannot_be_changed_or_deleted()
    {
        await using var host = await setup.StartAsync(gitOwns: kind => kind == "TelemetryDestination");
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var destination = await CreateAsync(client, placement, Settings(placement.SecretId));

        using var changed = await client.PutAsJsonAsync(
            $"{Route}/{destination.Id}",
            new { expectedRevision = 1, settings = Settings(null) });
        await AssertProblemAsync(changed, HttpStatusCode.Conflict, "telemetry.git-owned");
        using var deleted = await client.DeleteAsync($"{Route}/{destination.Id}?expectedRevision=1");
        await AssertProblemAsync(deleted, HttpStatusCode.Conflict, "telemetry.git-owned");

        Assert.Equal(1, (await setup.Destinations.Find(_ => true).SingleAsync()).Revision);
    }

    [Fact]
    public async Task Another_tenant_neither_sees_nor_changes_a_destination()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var destination = await CreateAsync(client, placement, Settings(placement.SecretId));
        var otherTenant = ObjectId.GenerateNewId().ToString();
        await host.SeedTenantAsync(otherTenant);
        using var other = Client(host, otherTenant);

        using var read = await other.GetAsync($"{Route}/{destination.Id}");
        await AssertProblemAsync(read, HttpStatusCode.NotFound, "telemetry.destination-not-found");
        using var update = await other.PutAsJsonAsync(
            $"{Route}/{destination.Id}",
            new { expectedRevision = 1, settings = Settings(null) });
        await AssertProblemAsync(update, HttpStatusCode.NotFound, "telemetry.destination-not-found");
        using var delete = await other.DeleteAsync($"{Route}/{destination.Id}?expectedRevision=1");
        await AssertProblemAsync(delete, HttpStatusCode.NotFound, "telemetry.destination-not-found");
        Assert.Equal(0, (await other.GetFromJsonAsync<JsonElement>(Route)).GetProperty("totalCount").GetInt64());
        Assert.Equal(1, (await client.GetFromJsonAsync<JsonElement>(Route)).GetProperty("totalCount").GetInt64());
    }

    [Fact]
    public async Task Invalid_settings_are_rejected_before_authorization_and_storage()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        object?[] invalid =
        [
            null,
            Settings(null, endpoint: "not-a-url"),
            Settings(null, endpoint: "https://user:password@otlp.example"),
            Settings(null, endpoint: "http://otlp.example"),
            Settings(null, tls: new { mode = "Insecure" }),
            Settings(placement.SecretId, endpoint: "http://otlp.example", tls: new { mode = "Insecure" }),
            Settings(null, tls: new { mode = "CustomCa" }),
            Settings("not-an-id"),
            Settings(placement.SecretId, "bad key"),
            new { kind = "External", endpoint = "https://otlp.example", protocol = "Grpc" },
            new
            {
                kind = "External",
                endpoint = "https://otlp.example",
                protocol = "Grpc",
                headers = new[] { new { name = "authorization" } },
                tls = new { mode = "SystemTrust" },
            },
            new
            {
                kind = "External",
                endpoint = "https://otlp.example",
                protocol = "Grpc",
                headers = new object?[] { null },
                tls = new { mode = "SystemTrust" },
            },
        ];
        foreach (var settings in invalid)
        {
            using var response = await client.PostAsJsonAsync(Route, Body(placement, settings!));
            Assert.True(
                response.StatusCode == HttpStatusCode.BadRequest,
                $"{JsonSerializer.Serialize(settings)}: {response.StatusCode}");
        }

        using var plain = await client.PostAsJsonAsync(
            Route,
            Body(placement, Settings(null, endpoint: "http://otlp.example", tls: new { mode = "Insecure" })));
        Assert.Equal(HttpStatusCode.Created, plain.StatusCode);
        Assert.Equal(1, await setup.Destinations.CountDocumentsAsync(_ => true));
    }

    [Fact]
    public async Task An_isolation_scope_with_a_destination_cannot_be_deleted()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        await CreateAsync(client, placement, Settings(null));
        await using var scope = host.Services.CreateAsyncScope();
        var guards = scope.ServiceProvider.GetServices<IIsolationScopeReferenceGuard>().ToArray();
        using var session = await mongo.Client.StartSessionAsync();

        Assert.True(await ReferencedAsync(placement.ScopeId));
        Assert.False(await ReferencedAsync(ObjectId.GenerateNewId().ToString()));

        async Task<bool> ReferencedAsync(string scopeId)
        {
            foreach (var guard in guards)
                if (await guard.EnsureUnreferencedAsync(
                        new(TestPlatformDefaults.TenantId, placement.GroupId, scopeId),
                        session) is IsolationScopeReferenced)
                    return true;
            return false;
        }
    }

    private static async Task<TelemetryDestinationDto> CreateAsync(
        HttpClient client,
        TelemetryPlacement placement,
        object settings)
    {
        using var response = await client.PostAsJsonAsync(Route, Body(placement, settings));
        return await ReadAsync(response, HttpStatusCode.Created);
    }

    private static async Task<TelemetryDestinationDto> UpdateAsync(
        HttpClient client,
        string id,
        long expectedRevision,
        object settings)
    {
        using var response = await client.PutAsJsonAsync($"{Route}/{id}", new { expectedRevision, settings });
        return await ReadAsync(response, HttpStatusCode.OK);
    }

    private static async Task<TelemetryDestinationDto> ReadAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{response.StatusCode}: {body}");
        return JsonSerializer.Deserialize<TelemetryDestinationDto>(body, Json)!;
    }

    private static async Task AssertProblemAsync(
        HttpResponseMessage response,
        HttpStatusCode status,
        string code)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"{response.StatusCode}: {body}");
        Assert.Equal(code, JsonDocument.Parse(body).RootElement.GetProperty("code").GetString());
    }

    private static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };
}
