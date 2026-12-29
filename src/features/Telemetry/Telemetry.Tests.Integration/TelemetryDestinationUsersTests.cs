// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net.Http.Json;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Testing;
using Xunit;
using static Pole.Features.Telemetry.Tests.Integration.TelemetryTestSetup;

namespace Pole.Features.Telemetry.Tests.Integration;

/// <summary>Who sends to a destination, and whom the default of a group reaches.</summary>
[Collection(TelemetryMongoCollection.Collection)]
public sealed class TelemetryDestinationUsersTests(
    MongoReplicaSetFixture mongo
) : IAsyncLifetime
{
    private static readonly object All = new { logs = true, metrics = true, traces = true };
    private readonly TelemetryTestSetup setup = new(mongo);

    public Task InitializeAsync() => mongo.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Users_are_the_default_and_then_the_services_with_what_they_can_send()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var used = await DestinationAsync(client, placement, "used");
        var unused = await DestinationAsync(client, placement, "unused");
        var services = new List<string>();
        for (var index = 0; index < 3; index++)
        {
            var service = await RegisterServiceAsync(host, placement.GroupId);
            services.Add(service);
            await BindAsync(client, service, Delivery(used));
        }

        // It only follows the default, so it is no user of its own.
        await RegisterServiceAsync(host, placement.GroupId);
        await SetDefaultAsync(client, placement.GroupId, used);

        var first = await UsersAsync(client, used.ToUpperInvariant(), 1);
        var second = await UsersAsync(client, used, 2);
        Assert.Equal((4, 2), (Total(first), first.GetProperty("visible").GetProperty("totalPages").GetInt32()));
        Assert.False(first.GetProperty("hiddenUsers").GetBoolean());
        var users = Items(first).Concat(Items(second)).ToArray();
        Assert.Equal("GroupDefault", users[0].GetProperty("kind").GetString());
        Assert.Equal(placement.GroupId, users[0].GetProperty("resourceGroupId").GetString());
        Assert.True(users[0].GetProperty("signals").GetProperty("traces").GetBoolean());
        Assert.Equal(services, users[1..].Select(user => user.GetProperty("resourceId").GetString()));
        Assert.All(
            users[1..],
            user =>
            {
                Assert.Equal(
                    "service-" + user.GetProperty("resourceId").GetString(),
                    user.GetProperty("name").GetString());
                Assert.True(user.GetProperty("signals").GetProperty("metrics").GetBoolean());
                Assert.False(user.GetProperty("signals").GetProperty("traces").GetBoolean());
            });
        Assert.Equal(0, Total(await UsersAsync(client, unused, 1)));

        var listed = Items(await client.GetFromJsonAsync<JsonElement>(Route), "items")
            .ToDictionary(
                item => item.GetProperty("name").GetString()!,
                item => item.GetProperty("usedBy").GetRawText());
        Assert.Equal(
            $$"""{"groupDefaults":1,"firstGroupIds":["{{placement.GroupId}}"],"resources":3,"hiddenUsers":false}""",
            listed["used"]);
        Assert.Equal("""{"groupDefaults":0,"firstGroupIds":[],"resources":0,"hiddenUsers":false}""", listed["unused"]);
        Assert.Equal(
            listed["used"],
            (await client.GetFromJsonAsync<JsonElement>($"{Route}/{used}")).GetProperty("usedBy").GetRawText());
    }

    [Fact]
    public async Task Services_of_a_group_are_counted_by_what_its_default_means_to_them()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var destination = await DestinationAsync(client, placement, "traces");
        var own = await RegisterServiceAsync(host, placement.GroupId);
        await BindAsync(client, own, Delivery(destination));
        var off = await RegisterServiceAsync(host, placement.GroupId);
        await BindAsync(client, off, new { kind = "OptedOut" });
        await RegisterServiceAsync(host, placement.GroupId, TestTelemetryService.Unbindable);
        for (var index = 0; index < 11; index++)
            await RegisterServiceAsync(host, placement.GroupId);

        // The form shows it before the group has a default.
        var services = await client.GetFromJsonAsync<JsonElement>(
            $"/api/v1/telemetry/group-defaults/{placement.GroupId}/services");

        Assert.Equal((11, 10), Part("followDefault"));
        Assert.Equal((1, 1), Part("ownDestination"));
        Assert.Equal((1, 1), Part("optedOut"));
        Assert.Equal(own, First("ownDestination").GetProperty("resourceId").GetString());
        Assert.Equal("service-" + off, First("optedOut").GetProperty("name").GetString());
        var names = Items(services.GetProperty("followDefault"), "first")
            .Select(item => item.GetProperty("name").GetString())
            .ToArray();
        Assert.Equal(names.Order(StringComparer.Ordinal), names);
        Assert.DoesNotContain(destination, services.GetRawText());

        (int, int) Part(string name) => (services.GetProperty(name).GetProperty("count").GetInt32(),
            Items(services.GetProperty(name), "first").Length);

        JsonElement First(string name) => Items(services.GetProperty(name), "first")[0];
    }

    [Fact]
    public async Task The_answer_for_a_service_says_what_its_type_can_send()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var service = await RegisterServiceAsync(host, placement.GroupId);

        var telemetry = await client.GetFromJsonAsync<JsonElement>(
            $"/api/v1/telemetry/bindings?resourceType={Uri.EscapeDataString(TestTelemetryService.Bindable)}&resourceId={service}");

        Assert.Equal("""{"logs":true,"metrics":true,"traces":false}""", telemetry.GetProperty("canSend").GetRawText());
    }

    [Fact]
    public async Task A_page_of_destinations_needs_the_same_queries_for_any_number_and_all_use_an_index()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        for (var index = 0; index < 8; index++)
        {
            var destination = await DestinationAsync(client, placement, $"destination-{index}");
            for (var service = 0; service < 4; service++)
                await BindAsync(client, await RegisterServiceAsync(host, placement.GroupId), Delivery(destination));
            if (index == 0)
                await SetDefaultAsync(client, placement.GroupId, destination);
        }

        var one = await QueriesAsync(() => client.GetStringAsync($"{Route}?pageSize=1"));
        var eight = await QueriesAsync(() => client.GetStringAsync($"{Route}?pageSize=8"));
        Assert.Equal(one.Select(query => query.Collection), eight.Select(query => query.Collection));
        var destinationId = Items(await client.GetFromJsonAsync<JsonElement>(Route), "items")[0].GetProperty("id");
        var users = await QueriesAsync(() => client.GetStringAsync($"{Route}/{destinationId}/users"));
        var services = await QueriesAsync(() => client.GetStringAsync(
            $"/api/v1/telemetry/group-defaults/{placement.GroupId}/services"));

        Assert.All([.. one, .. eight, .. users, .. services], query => Assert.DoesNotContain("COLLSCAN", query.Plan));
        foreach (var queries in new[] { eight, users })
        {
            const string byDestination = "IXSCAN { TenantId: 1, Delivery.DestinationId: 1 }";
            Assert.Equal(byDestination, Assert.Single(queries, query => query.Collection == "TelemetryBindings").Plan);
            Assert.Equal(
                byDestination,
                Assert.Single(queries, query => query.Collection == "TelemetryGroupDefaults").Plan);
        }

        Assert.Equal(["ResourceRegistrations", "TelemetryBindings"], services.Select(query => query.Collection));
    }

    [Theory]
    [InlineData("pageSize=101")]
    [InlineData("pageSize=0")]
    [InlineData("pageNumber=0")]
    public async Task Users_have_the_same_page_limits_as_destinations(string page)
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var destination = await DestinationAsync(client, await PlacementAsync(client), "traces");

        using var response = await client.GetAsync($"{Route}/{destination}/users?{page}");

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>The queries on telemetry and registrations during one request, from the profiler of the database.</summary>
    private async Task<IReadOnlyList<(string Collection, string Plan)>> QueriesAsync(Func<Task> request)
    {
        await mongo.Database.RunCommandAsync<BsonDocument>(new BsonDocument("profile", 2));
        try
        {
            await request();
        }
        finally
        {
            await mongo.Database.RunCommandAsync<BsonDocument>(new BsonDocument("profile", 0));
        }

        var profile = mongo.Database.GetCollection<BsonDocument>("system.profile");
        var recorded = await profile.Find(FilterDefinition<BsonDocument>.Empty)
            .SortBy(entry => entry["ts"])
            .ToListAsync();
        await mongo.Database.DropCollectionAsync("system.profile");
        return
        [
            .. recorded.Select(entry => (Collection: entry["ns"].AsString.Split('.', 2)[1],
                    Plan: entry.GetValue("planSummary", "").AsString))
                .Where(entry => entry.Collection.StartsWith("Telemetry", StringComparison.Ordinal) ||
                    entry.Collection == "ResourceRegistrations")
                .Order(),
        ];
    }

    private static object Delivery(string destinationId) => new { kind = "Destination", destinationId, signals = All };

    private static async Task<string> DestinationAsync(
        HttpClient client,
        TelemetryPlacement placement,
        string name)
    {
        using var response = await client.PostAsJsonAsync(Route, Body(placement, Settings(null), name));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    private static async Task BindAsync(
        HttpClient client,
        string service,
        object delivery)
    {
        using var response = await client.PutAsJsonAsync(
            "/api/v1/telemetry/bindings",
            new
            {
                resourceType = TestTelemetryService.Bindable,
                resourceId = service,
                expectedRevision = 0,
                delivery,
            });
        response.EnsureSuccessStatusCode();
    }

    private static async Task SetDefaultAsync(
        HttpClient client,
        string groupId,
        string destinationId)
    {
        using var response = await client.PutAsJsonAsync(
            $"/api/v1/telemetry/group-defaults/{groupId}",
            new { expectedRevision = 0, delivery = new { destinationId, signals = All } });
        response.EnsureSuccessStatusCode();
    }

    private static Task<JsonElement> UsersAsync(
        HttpClient client,
        string destinationId,
        int page) =>
        client.GetFromJsonAsync<JsonElement>($"{Route}/{destinationId}/users?pageNumber={page}&pageSize=2");

    private static int Total(JsonElement users) => users.GetProperty("visible").GetProperty("totalCount").GetInt32();

    private static JsonElement[] Items(JsonElement users) => Items(users.GetProperty("visible"), "items");

    private static JsonElement[] Items(JsonElement parent, string name) =>
        [.. parent.GetProperty(name).EnumerateArray()];
}
