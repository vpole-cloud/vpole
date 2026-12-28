// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Telemetry.Application.Exporter;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.Telemetry.Domain;
using Pole.Testing;
using Xunit;
using static Pole.Features.Telemetry.Tests.Integration.TelemetryTestSetup;

namespace Pole.Features.Telemetry.Tests.Integration;

/// <summary>From an observation of the exporter to the answers of the API.</summary>
[Collection(TelemetryMongoCollection.Collection)]
public sealed class TelemetryDeliveryStateTests(
    MongoReplicaSetFixture mongo
) : IAsyncLifetime
{
    private static readonly TelemetrySignalObservation Nothing = new(false, false, false, null);
    private static readonly TelemetrySignalObservation Delivered = new(true, false, false, null);

    private static readonly TelemetrySignalObservation Rejected = new(
        false,
        true,
        false,
        TelemetryDeliveryFailure.CredentialsRejected);

    private readonly TelemetryTestSetup setup = new(mongo);

    private IMongoCollection<TelemetryDeliveryCheckpoint> Checkpoints =>
        mongo.Database.GetCollection<TelemetryDeliveryCheckpoint>("TelemetryDeliveryCheckpoints");

    private IMongoCollection<TelemetrySenderWithoutHeader> Senders =>
        mongo.Database.GetCollection<TelemetrySenderWithoutHeader>("TelemetrySendersWithoutHeader");

    public Task InitializeAsync() => mongo.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task The_list_the_destination_and_the_service_show_the_same_state()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var used = await DestinationAsync(client, placement, "used");
        var unused = await DestinationAsync(client, placement, "unused");
        var service = await RegisterServiceAsync(host, placement.GroupId);
        Assert.Equal("NotUsed", State(await DestinationStateAsync(client, used)));

        await BindAsync(client, service, used, new { logs = true, metrics = true, traces = false }, 0);
        var before = await DestinationStateAsync(client, used);
        Assert.Equal(("NoData", null), (State(before), before.GetProperty("checkedAtUtc").GetString()));
        Assert.Equal(JsonValueKind.Null, before.GetProperty("traces").ValueKind);

        Assert.True(await CheckAsync(host, Observation((used, new(1, Rejected, Delivered, null)))));

        using var page = JsonDocument.Parse(await client.GetStringAsync(Route));
        var listed = page.RootElement
            .GetProperty("items")
            .EnumerateArray()
            .ToDictionary(item => item.GetProperty("id").GetString()!, item => item.GetProperty("delivery"));
        Assert.Equal("NotUsed", State(listed[unused]));
        var binding = await BindingAsync(client, service);
        foreach (var state in (JsonElement[])
                 [
                     listed[used], await DestinationStateAsync(client, used),
                     binding.GetProperty("effective").GetProperty("delivery"),
                 ])
        {
            Assert.Equal("Failing", State(state));
            Assert.Equal("CredentialsRejected", state.GetProperty("reason").GetString());
            Assert.NotEqual(JsonValueKind.Null, state.GetProperty("checkedAtUtc").ValueKind);
            Assert.Equal("Failing", State(state.GetProperty("logs")));
            Assert.Equal("Delivering", State(state.GetProperty("metrics")));
            Assert.Equal(JsonValueKind.String, state.GetProperty("metrics").GetProperty("lastAcceptedAtUtc").ValueKind);
            Assert.Equal(JsonValueKind.Null, state.GetProperty("traces").ValueKind);
        }

        // The service sends only what works. The destination still fails for others.
        var other = await RegisterServiceAsync(host, placement.GroupId);
        await BindAsync(client, other, used, new { logs = false, metrics = true, traces = false }, 0);
        Assert.Equal(
            "Delivering",
            State((await BindingAsync(client, other)).GetProperty("effective").GetProperty("delivery")));

        // Nobody sends there now, and a later use begins again.
        await MakeDueAsync();
        Assert.True(await CheckAsync(host, Observation()));
        Assert.Equal("NoData", State(await DestinationStateAsync(client, used)));
    }

    [Fact]
    public async Task Failing_traces_of_others_are_no_failure_of_a_service_that_cannot_send_traces()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var destination = await DestinationAsync(client, placement, "shared");
        // As PostgreSQL, the kind of this service has no OTLP. It follows a default that also has traces.
        var service = await RegisterServiceAsync(host, placement.GroupId);
        using var saved = await client.PutAsJsonAsync(
            $"/api/v1/telemetry/group-defaults/{placement.GroupId}",
            new
            {
                expectedRevision = 0,
                delivery = new
                    { destinationId = destination, signals = new { logs = true, metrics = true, traces = true } },
            });
        saved.EnsureSuccessStatusCode();

        Assert.True(await CheckAsync(host, Observation((destination, new(1, Delivered, Delivered, Rejected)))));

        Assert.Equal("Failing", State(await DestinationStateAsync(client, destination)));
        var state = (await BindingAsync(client, service)).GetProperty("effective").GetProperty("delivery");
        Assert.Equal("Delivering", State(state));
        Assert.Equal(JsonValueKind.Null, state.GetProperty("traces").ValueKind);
    }

    [Fact]
    public async Task Without_an_answer_the_last_state_and_its_time_stay()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var destination = await DestinationAsync(client, placement, "traces");
        var service = await RegisterServiceAsync(host, placement.GroupId);
        await BindAsync(client, service, destination, new { logs = true, metrics = false, traces = false }, 0);
        var position = new DateTime(2026, 12, 28, 10, 0, 0, DateTimeKind.Utc);
        await CheckAsync(
            host,
            Observation((destination, new(1, Delivered, null, null))) with
            {
                ReadUntil = ImmutableDictionary<string, DateTime>.Empty.Add("pod.with.dots", position),
            });
        var state = (await DestinationStateAsync(client, destination)).GetRawText();

        await MakeDueAsync();
        Assert.True(await CheckAsync(host, null));
        await MakeDueAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(
            host,
            check =>
            {
                Assert.Equal(position, Assert.Single(check.ReadUntil).Value);
                throw new InvalidOperationException("The cluster does not answer.");
            }));

        Assert.Equal(state, (await DestinationStateAsync(client, destination)).GetRawText());
        Assert.Equal(DateTime.UnixEpoch, (await Checkpoints.Find(_ => true).SingleAsync()).LeaseExpiresAtUtc);
    }

    [Fact]
    public async Task Without_an_exporter_everything_that_is_used_fails_until_it_runs_again()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var destination = await DestinationAsync(client, placement, "traces");
        var unused = await DestinationAsync(client, placement, "unused");
        var service = await RegisterServiceAsync(host, placement.GroupId);
        await BindAsync(client, service, destination, new { logs = true, metrics = true, traces = false }, 0);
        await CheckAsync(host, Observation((destination, new(1, Delivered, Nothing, null))));
        var accepted = (await DestinationStateAsync(client, destination)).GetProperty("logs")
            .GetProperty("lastAcceptedAtUtc")
            .GetString();

        await MakeDueAsync();
        Assert.True(await CheckAsync(host, new TelemetryExporterStopped()));
        var state = await DestinationStateAsync(client, destination);
        await MakeDueAsync();
        Assert.True(await CheckAsync(host, new TelemetryExporterStopped()));

        Assert.Equal("Failing", State(state));
        Assert.Equal("CollectorUnavailable", state.GetProperty("reason").GetString());
        Assert.Equal("Failing", State(state.GetProperty("metrics")));
        Assert.Equal(JsonValueKind.Null, state.GetProperty("traces").ValueKind);
        Assert.Equal(accepted, state.GetProperty("logs").GetProperty("lastAcceptedAtUtc").GetString());
        var later = await DestinationStateAsync(client, destination);
        Assert.Equal(state.GetProperty("sinceUtc").GetString(), later.GetProperty("sinceUtc").GetString());
        Assert.NotEqual(state.GetProperty("checkedAtUtc").GetString(), later.GetProperty("checkedAtUtc").GetString());
        Assert.Equal(
            "CollectorUnavailable",
            (await BindingAsync(client, service)).GetProperty("effective")
            .GetProperty("delivery")
            .GetProperty("reason")
            .GetString());
        Assert.Equal("NotUsed", State(await DestinationStateAsync(client, unused)));

        // It does not run again yet.
        await MakeDueAsync();
        await CheckAsync(host, null);
        Assert.Equal(
            "CollectorUnavailable",
            (await DestinationStateAsync(client, destination)).GetProperty("reason").GetString());

        // It runs again, but vPole has no right to read its log. The states from before the stop are back.
        await MakeDueAsync();
        await CheckAsync(host, new TelemetryExporterUnreadable());
        var unreadable = await DestinationStateAsync(client, destination);
        Assert.Equal("Delivering", State(unreadable.GetProperty("logs")));
        Assert.Equal("NoData", State(unreadable.GetProperty("metrics")));
        Assert.Equal(later.GetProperty("checkedAtUtc").GetString(), unreadable.GetProperty("checkedAtUtc").GetString());

        // A new exporter has another number for the same settings.
        await MakeDueAsync();
        await CheckAsync(host, Observation((destination, new(2, Nothing, Nothing, null))));
        Assert.Equal("NoData", State(await DestinationStateAsync(client, destination)));
    }

    [Fact]
    public void Every_failure_that_the_exporter_reports_has_the_reason_of_the_same_name() => Assert.All(
        Enum.GetValues<TelemetryDeliveryFailure>(),
        failure => Assert.Equal(failure.ToString(), TelemetryDeliveryChecks.ToDomain(failure).ToString()));

    [Fact]
    public async Task Servers_that_ask_at_the_same_time_get_one_check_and_a_late_one_changes_nothing()
    {
        await using var host = await setup.StartAsync();
        var sender = new TelemetrySender(TestPlatformDefaults.TenantId, ObjectId.GenerateNewId().ToString());
        var dropped = Observation() with
        {
            Dropped = [new DroppedTelemetry(sender, TelemetrySignalKind.Logs, 5, DateTime.UtcNow)],
        };

        var checks = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => CheckAsync(host, dropped)));
        Assert.Single(checks, ran => ran);
        Assert.False(await CheckAsync(host, dropped));

        await MakeDueAsync();
        await RunAsync(
            host,
            async _ =>
            {
                // This server was too slow: its lease has ended, and another one has read the same lines.
                await Checkpoints.UpdateOneAsync(
                    _ => true,
                    Builders<TelemetryDeliveryCheckpoint>.Update
                        .Set(checkpoint => checkpoint.LeaseExpiresAtUtc, DateTime.UnixEpoch)
                        .Set(checkpoint => checkpoint.DueAtUtc, DateTime.UnixEpoch));
                Assert.True(await CheckAsync(host, dropped));
                return dropped;
            });

        Assert.Equal(10, (await Senders.Find(_ => true).SingleAsync()).Dropped.Logs!.Count);
    }

    [Fact]
    public async Task Data_without_the_header_is_shown_at_the_service_and_other_headers_only_in_total()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var service = await RegisterServiceAsync(host, placement.GroupId);
        var silent = await RegisterServiceAsync(host, placement.GroupId);
        var now = DateTime.UtcNow;
        var sender = new TelemetrySender(TestPlatformDefaults.TenantId, service);
        var old = new TelemetrySender(TestPlatformDefaults.TenantId, silent);
        // Another tenant has more senders than vPole keeps, and comes first.
        var foreign = ObjectId.GenerateNewId().ToString();
        var many = Enumerable.Range(0, 1_100)
            .Select(_ => new DroppedTelemetry(
                new TelemetrySender(foreign, ObjectId.GenerateNewId().ToString()),
                TelemetrySignalKind.Logs,
                1,
                now));

        await CheckAsync(
            host,
            Observation() with
            {
                Dropped =
                [
                    .. many, new DroppedTelemetry(sender, TelemetrySignalKind.Traces, 5, now.AddMinutes(-2)),
                    new DroppedTelemetry(old, TelemetrySignalKind.Logs, 5, now.AddMinutes(-61)),
                    new DroppedTelemetry(null, TelemetrySignalKind.Metrics, 3, now),
                ],
            });
        await MakeDueAsync();
        await CheckAsync(
            host,
            Observation() with
            {
                Dropped = [new DroppedTelemetry(sender, TelemetrySignalKind.Traces, 2, now)],
            });

        var dropped = (await BindingAsync(client, service)).GetProperty("droppedWithoutHeader");
        Assert.Equal(7, dropped.GetProperty("traces").GetProperty("count").GetInt64());
        Assert.True(
            dropped.GetProperty("traces").GetProperty("sinceUtc").GetDateTime() <
            dropped.GetProperty("traces").GetProperty("lastAtUtc").GetDateTime());
        Assert.Equal(JsonValueKind.Null, dropped.GetProperty("logs").ValueKind);
        Assert.Equal(
            JsonValueKind.Null,
            (await BindingAsync(client, silent)).GetProperty("droppedWithoutHeader").ValueKind);
        Assert.Equal(100, await Senders.CountDocumentsAsync(stored => stored.TenantId == foreign));

        client.DefaultRequestHeaders.Remove(TenantHeaders.TenantId);
        client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");
        var status = await client.GetFromJsonAsync<JsonElement>("/api/v1/platform/telemetry/collector");
        Assert.Equal(
            3,
            status.GetProperty("droppedWithOtherHeader").GetProperty("metrics").GetProperty("count").GetInt64());
        Assert.DoesNotContain(service, status.GetRawText(), StringComparison.Ordinal);
    }

    private static TelemetryDeliveryObservation Observation(
        params (string Id, RunningTelemetryDestination Destination)[] destinations) => new(
        ImmutableDictionary<string, DateTime>.Empty,
        destinations.ToImmutableDictionary(item => item.Id, item => (TelemetryDestinationObservation)item.Destination),
        []);

    private static Task<bool> CheckAsync(FeatureTestHost host, TelemetryExporterObservation? observation) =>
        RunAsync(host, _ => Task.FromResult(observation));

    private static async Task<bool> RunAsync(
        FeatureTestHost host,
        Func<TelemetryDeliveryCheck, Task<TelemetryExporterObservation?>> work)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<RunTelemetryDeliveryCheck>()((check, _) => work(check));
    }

    private Task MakeDueAsync() => Checkpoints.UpdateOneAsync(
        _ => true,
        Builders<TelemetryDeliveryCheckpoint>.Update.Set(checkpoint => checkpoint.DueAtUtc, DateTime.UnixEpoch));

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
        string destinationId,
        object signals,
        long revision)
    {
        using var response = await client.PutAsJsonAsync(
            "/api/v1/telemetry/bindings",
            new
            {
                resourceType = TestTelemetryService.Bindable,
                resourceId = service,
                expectedRevision = revision,
                delivery = new { kind = "Destination", destinationId, signals },
            });
        response.EnsureSuccessStatusCode();
    }

    private static Task<JsonElement> BindingAsync(HttpClient client, string service) =>
        client.GetFromJsonAsync<JsonElement>(
            $"/api/v1/telemetry/bindings?resourceType={Uri.EscapeDataString(TestTelemetryService.Bindable)}&resourceId={service}");

    private static async Task<JsonElement> DestinationStateAsync(HttpClient client, string id) =>
        (await client.GetFromJsonAsync<JsonElement>($"{Route}/{id}")).GetProperty("delivery");

    private static string? State(JsonElement delivery) => delivery.GetProperty("state").GetString();
}
