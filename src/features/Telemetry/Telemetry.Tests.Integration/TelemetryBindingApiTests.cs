// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Events.Abstractions;
using Pole.Features.ResourceGroups.Events;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Secrets.Events;
using Pole.Features.Telemetry.Application.Consumers;
using Pole.Features.Telemetry.Application.Destinations;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.Telemetry.Domain;
using Pole.Testing;
using Pole.Workloads;
using Xunit;
using static Pole.Features.Telemetry.Tests.Integration.TelemetryTestSetup;

namespace Pole.Features.Telemetry.Tests.Integration;

[Collection(TelemetryMongoCollection.Collection)]
public sealed class TelemetryBindingApiTests(
    MongoReplicaSetFixture mongo
) : IAsyncLifetime
{
    private const string Bindings = "/api/v1/telemetry/bindings";
    private const string Defaults = "/api/v1/telemetry/group-defaults";
    private const string EffectiveChanged = "effective-destination-changed";
    private readonly TelemetryTestSetup setup = new(mongo);

    private static object OptedOut => new { kind = "OptedOut" };

    public Task InitializeAsync() => mongo.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task A_resource_follows_later_default_changes_until_it_binds_or_opts_out()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var first = await DestinationAsync(client, placement, "first");
        var second = await DestinationAsync(client, placement, "second");
        var service = await RegisterServiceAsync(host, placement.GroupId);

        Assert.Equal("NotConfigured", await EffectiveKindAsync(client, service));
        Assert.IsType<TelemetryNotConfigured>(await ContractAsync(host, service));

        await SetDefaultAsync(client, placement.GroupId, first, 0);
        Assert.Equal((first, TelemetryDeliverySource.ResourceGroup), await DeliveredAsync(host, service));
        await SetDefaultAsync(client, placement.GroupId, second, 1);
        Assert.Equal((second, TelemetryDeliverySource.ResourceGroup), await DeliveredAsync(host, service));

        var bound = await SetAsync(client, service, 0, To(first));
        Assert.Equal(1, bound.GetProperty("binding").GetProperty("revision").GetInt64());
        Assert.Equal((first, TelemetryDeliverySource.Resource), await DeliveredAsync(host, service));

        await SetAsync(client, service, 1, OptedOut);
        Assert.Equal("OptedOut", await EffectiveKindAsync(client, service));
        Assert.IsType<TelemetryOptedOut>(await ContractAsync(host, service));

        using var removed = await client.DeleteAsync($"{Query(service)}&expectedRevision=2");
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.Equal((second, TelemetryDeliverySource.ResourceGroup), await DeliveredAsync(host, service));

        using var noDefault = await client.DeleteAsync($"{Defaults}/{placement.GroupId}?expectedRevision=2");
        Assert.Equal(HttpStatusCode.NoContent, noDefault.StatusCode);
        Assert.Equal("NotConfigured", await EffectiveKindAsync(client, service));

        // Three default changes and three binding changes, each with one event and one record.
        var events = await EffectiveEventsAsync();
        Assert.Equal(6, events.Count);
        Assert.Equal(3, events.Count(json => json.Contains("\"resource-group\"", StringComparison.Ordinal)));
        Assert.All(events, json => Assert.DoesNotContain(first, json));
        Assert.Equal(
            [
                "pole/telemetry-group-default.set", "pole/telemetry-group-default.set", "pole/telemetry-binding.set",
                "pole/telemetry-binding.set", "pole/telemetry-binding.removed", "pole/telemetry-group-default.removed",
            ],
            (await setup.AuditAsync()).Select(record => record.ActionId)
            .Where(action => !action.StartsWith("pole/telemetry-destination.", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Repeated_choices_change_nothing_and_stale_revisions_conflict()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var destination = await DestinationAsync(client, placement, "traces");
        var service = await RegisterServiceAsync(host, placement.GroupId);
        await SetAsync(client, service, 0, To(destination));
        await SetDefaultAsync(client, placement.GroupId, destination, 0);
        var audit = (await setup.AuditAsync()).Count;

        await SetAsync(client, service, 1, To(destination));
        await SetDefaultAsync(client, placement.GroupId, destination, 1);
        Assert.Equal(2, (await EffectiveEventsAsync()).Count);
        Assert.Equal(audit, (await setup.AuditAsync()).Count);

        using var stale = await client.PutAsJsonAsync(Bindings, Binding(service, 0, OptedOut));
        await AssertProblemAsync(stale, HttpStatusCode.Conflict, "telemetry.binding-revision-conflict");
        using var staleRemoval = await client.DeleteAsync($"{Query(service)}&expectedRevision=2");
        await AssertProblemAsync(staleRemoval, HttpStatusCode.Conflict, "telemetry.binding-revision-conflict");
        using var staleDefault = await client.PutAsJsonAsync(
            $"{Defaults}/{placement.GroupId}",
            new { expectedRevision = 0, delivery = Input(destination) });
        await AssertProblemAsync(staleDefault, HttpStatusCode.Conflict, "telemetry.group-default-revision-conflict");

        var unbound = await RegisterServiceAsync(host, placement.GroupId);
        using var missing = await client.DeleteAsync($"{Query(unbound)}&expectedRevision=1");
        await AssertProblemAsync(missing, HttpStatusCode.NotFound, "telemetry.binding-not-found");
    }

    [Fact]
    public async Task A_binding_that_Git_manages_cannot_be_changed_or_removed()
    {
        await using var host = await setup.StartAsync(gitOwns: kind => kind == "TelemetryBinding");
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var service = await RegisterServiceAsync(host, placement.GroupId);
        await SetAsync(client, service, 0, OptedOut);
        var destination = await DestinationAsync(client, placement, "traces");

        using var changed = await client.PutAsJsonAsync(Bindings, Binding(service, 1, To(destination)));
        await AssertProblemAsync(changed, HttpStatusCode.Conflict, "telemetry.git-owned");
        using var removed = await client.DeleteAsync($"{Query(service)}&expectedRevision=1");
        await AssertProblemAsync(removed, HttpStatusCode.Conflict, "telemetry.git-owned");

        Assert.Equal("OptedOut", await EffectiveKindAsync(client, service));
    }

    [Fact]
    public async Task Concurrent_first_bindings_of_a_resource_have_one_winner()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var destination = await DestinationAsync(client, placement, "traces");
        var service = await RegisterServiceAsync(host, placement.GroupId);

        var responses = await Task.WhenAll(
            Enumerable.Range(0, 4)
                .Select(index => client.PutAsJsonAsync(
                    Bindings,
                    Binding(service, 0, index % 2 == 0 ? To(destination) : OptedOut))));

        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK);
        Assert.Equal(3, responses.Count(response => response.StatusCode == HttpStatusCode.Conflict));
        Assert.Single(await EffectiveEventsAsync());
        foreach (var response in responses)
            response.Dispose();
    }

    [Fact]
    public async Task An_outbox_failure_rolls_back_the_choice_its_audit_record_and_the_destination_fence()
    {
        await using var host = await setup.StartAsync(failEffectiveChanges: true);
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var destination = await DestinationAsync(client, placement, "traces");
        var service = await RegisterServiceAsync(host, placement.GroupId);
        var before = await setup.Destinations.Find(_ => true).SingleAsync();

        await AssertInjectedFailureAsync(() => client.PutAsJsonAsync(Bindings, Binding(service, 0, To(destination))));
        await AssertInjectedFailureAsync(() => client.PutAsJsonAsync(
            $"{Defaults}/{placement.GroupId}",
            new { expectedRevision = 0, delivery = Input(destination) }));

        Assert.Equal("NotConfigured", await EffectiveKindAsync(client, service));
        Assert.Equal(before, await setup.Destinations.Find(_ => true).SingleAsync());
        Assert.Empty(await EffectiveEventsAsync());
        Assert.Single(await setup.AuditAsync());
    }

    [Fact]
    public async Task A_used_destination_cannot_be_deleted()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var destination = await DestinationAsync(client, placement, "traces");
        var service = await RegisterServiceAsync(host, placement.GroupId);

        await SetAsync(client, service, 0, To(destination));
        await AssertInUseAsync();
        await SetAsync(client, service, 1, OptedOut);
        await SetDefaultAsync(client, placement.GroupId, destination, 0);
        await AssertInUseAsync();
        using var removed = await client.DeleteAsync($"{Defaults}/{placement.GroupId}?expectedRevision=1");
        removed.EnsureSuccessStatusCode();
        using var deleted = await client.DeleteAsync($"{Route}/{destination}?expectedRevision=1");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        async Task AssertInUseAsync()
        {
            using var response = await client.DeleteAsync($"{Route}/{destination}?expectedRevision=1");
            var body = await AssertProblemAsync(response, HttpStatusCode.Conflict, "telemetry.destination-in-use");
            Assert.DoesNotContain(service, body);
        }
    }

    [Fact]
    public async Task Binding_and_deletion_at_the_same_time_never_leave_a_dangling_binding()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var destination = await DestinationAsync(client, placement, $"traces-{attempt}");
            var service = await RegisterServiceAsync(host, placement.GroupId);
            var binding = client.PutAsJsonAsync(Bindings, Binding(service, 0, To(destination)));
            var deletion = client.DeleteAsync($"{Route}/{destination}?expectedRevision=1");
            using var bound = await binding;
            using var deleted = await deletion;

            var expected = bound.StatusCode == HttpStatusCode.OK ? HttpStatusCode.Conflict : HttpStatusCode.NoContent;
            Assert.Equal(expected, deleted.StatusCode);
            Assert.Contains(bound.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.NotFound });
            Assert.Equal(
                bound.StatusCode == HttpStatusCode.OK,
                await setup.Destinations.Find(item => item.Id == destination).AnyAsync());
        }
    }

    [Fact]
    public async Task Deleted_resources_and_groups_leave_no_binding_or_default_and_duplicates_are_harmless()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var destination = await DestinationAsync(client, placement, "traces");
        var service = await RegisterServiceAsync(host, placement.GroupId);
        var kept = await RegisterServiceAsync(host, placement.GroupId);
        await SetAsync(client, service, 0, To(destination));
        await SetAsync(client, kept, 0, OptedOut);
        await SetDefaultAsync(client, placement.GroupId, destination, 0);

        await using var scope = host.Services.CreateAsyncScope();
        var resources
            = ActivatorUtilities.CreateInstance<RemoveTelemetryBindingOnResourceUnregistered>(scope.ServiceProvider);
        var groups = ActivatorUtilities.CreateInstance<RemoveTelemetryDefaultOnResourceGroupDeleted>(
            scope.ServiceProvider);
        for (var delivery = 0; delivery < 2; delivery++)
        {
            await resources.Handle(
                new ResourceUnregisteredEvent(placement.GroupId, TestTelemetryService.Bindable, service)
                {
                    EventCore = EventCore.Create(TestPlatformDefaults.TenantId),
                });
            await groups.Handle(
                new ResourceGroupDeletedEvent(placement.GroupId, "telemetry-tests", "", [], 2)
                {
                    EventCore = EventCore.Create(TestPlatformDefaults.TenantId),
                });
        }

        var remaining = await mongo.Database
            .GetCollection<TelemetryBinding>("TelemetryBindings")
            .Find(_ => true)
            .SingleAsync();
        Assert.Equal(kept, remaining.ResourceId);
        Assert.Equal(
            0,
            await mongo.Database.GetCollection<BsonDocument>("TelemetryGroupDefaults").CountDocumentsAsync(_ => true));
        Assert.Equal(5, (await EffectiveEventsAsync()).Count);
    }

    [Fact]
    public async Task Changed_credentials_are_reported_for_every_reference_and_read_by_contract()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var other = await SecretAsync(client, placement.GroupId, placement.ScopeId, "other");
        var header = await DestinationAsync(client, placement, "header", Settings(placement.SecretId));
        var certificate = await DestinationAsync(
            client,
            placement,
            "certificate",
            Settings(
                null,
                tls: new { mode = "CustomCa", certificate = new { secretId = placement.SecretId, key = "ca" } }));
        await DestinationAsync(client, placement, "unrelated", Settings(other));

        await using var scope = host.Services.CreateAsyncScope();
        var consumer = ActivatorUtilities.CreateInstance<ReportChangedTelemetryCredentials>(scope.ServiceProvider);
        await consumer.Handle(Changed(new SecretMetadataUpdated()));
        Assert.Empty(await CredentialChangesAsync());
        await consumer.Handle(Changed(new SecretRotated()));
        var rotations = await CredentialChangesAsync();
        Assert.Equal(2, rotations.Count);
        Assert.Contains(rotations, json => json.Contains(header, StringComparison.Ordinal));
        Assert.Contains(rotations, json => json.Contains(certificate, StringComparison.Ordinal));
        await consumer.Handle(Changed(new SecretBindingRemoved("binding")));
        Assert.Equal(4, (await CredentialChangesAsync()).Count);
        await consumer.Handle(Changed(new SecretBindingAdded("binding")));
        Assert.Equal(6, (await CredentialChangesAsync()).Count);

        var describe = scope.ServiceProvider.GetRequiredService<LoadTelemetryDestination>();
        var read = scope.ServiceProvider.GetRequiredService<ReadTelemetryDestinationCredentials>();
        var description = await describe(new(TestPlatformDefaults.TenantId, header));
        var connection = Assert.IsType<ExternalTelemetryConnection>(description!.Connection);
        Assert.Equal("https://otlp.example", connection.Endpoint);
        Assert.Equal("authorization", Assert.Single(connection.HeaderNames));
        var values = Assert.IsType<TelemetryDestinationCredentials>(
            (await read(new(TestPlatformDefaults.TenantId, header))).Value);
        Assert.Equal(SecretValue, values.Headers["Authorization"]);
        Assert.Null(values.CertificateAuthority);
        Assert.Equal(
            SecretValue,
            Assert.IsType<TelemetryDestinationCredentials>(
                    (await read(new(TestPlatformDefaults.TenantId, certificate))).Value)
                .CertificateAuthority);

        var foreign = ObjectId.GenerateNewId().ToString();
        Assert.Null(await describe(new(foreign, header)));
        Assert.IsType<TelemetryDestinationNotFound>((await read(new(foreign, header))).Value);
        await mongo.Database
            .GetCollection<BsonDocument>("Secrets")
            .UpdateManyAsync(new BsonDocument(), Builders<BsonDocument>.Update.Set("Bindings", new BsonArray()));
        Assert.IsType<TelemetryDestinationCredentialsDenied>(
            (await read(new(TestPlatformDefaults.TenantId, header))).Value);
        using var restored = await client.PutAsJsonAsync(
            $"{Route}/{header}",
            new { expectedRevision = 1, settings = Settings(placement.SecretId) });
        restored.EnsureSuccessStatusCode();
        Assert.IsType<TelemetryDestinationCredentials>((await read(new(TestPlatformDefaults.TenantId, header))).Value);

        var outage = new TelemetryDestinationConnections(
            scope.ServiceProvider.GetRequiredService<TelemetryDestinationReads>(),
            (_, _) => Task.FromResult<ReadConsumerSecretValuesOutcome>(new ManagedSecretEncryptionUnavailable()));
        Assert.IsType<TelemetryDestinationCredentialsUnavailable>(
            (await outage.ReadCredentialsAsync(new(TestPlatformDefaults.TenantId, header), default)).Value);

        SecretChangedEvent Changed(SecretChange change) => new(
            placement.SecretId,
            placement.GroupId,
            2,
            2,
            change,
            "exporter",
            EventCore.Create(TestPlatformDefaults.TenantId));

        async Task<List<string>> CredentialChangesAsync() =>
        [
            .. (await setup.EventsAsync()).Select(message => message.PayloadJson)
            .Where(json => json.Contains("\"CredentialsChanged\"", StringComparison.Ordinal)),
        ];
    }

    [Fact]
    public async Task Unsupported_unknown_foreign_and_invalid_targets_are_rejected_without_a_binding()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var destination = await DestinationAsync(client, placement, "traces");
        var service = await RegisterServiceAsync(host, placement.GroupId);
        var unbindable = await RegisterServiceAsync(host, placement.GroupId, TestTelemetryService.Unbindable);

        using var unsupported = await client.PutAsJsonAsync(
            Bindings,
            Binding(unbindable, 0, To(destination), TestTelemetryService.Unbindable));
        await AssertProblemAsync(unsupported, HttpStatusCode.UnprocessableEntity, "telemetry.resource-unsupported");
        using var unknownType = await client.PutAsJsonAsync(
            Bindings,
            Binding(service, 0, To(destination), "pole/unknown"));
        Assert.Equal(HttpStatusCode.BadRequest, unknownType.StatusCode);
        using var unknownResource = await client.PutAsJsonAsync(
            Bindings,
            Binding(ObjectId.GenerateNewId().ToString(), 0, OptedOut));
        await AssertProblemAsync(unknownResource, HttpStatusCode.NotFound, "test-telemetry-service.not-found");
        using var unknownDestination = await client.PutAsJsonAsync(
            Bindings,
            Binding(service, 0, To(ObjectId.GenerateNewId().ToString())));
        await AssertProblemAsync(unknownDestination, HttpStatusCode.NotFound, "telemetry.destination-not-found");
        using var noSignals = await client.PutAsJsonAsync(
            Bindings,
            Binding(
                service,
                0,
                new
                {
                    kind = "Destination",
                    destinationId = destination,
                    signals = new { logs = false, metrics = false, traces = false },
                }));
        Assert.Equal(HttpStatusCode.BadRequest, noSignals.StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
            Assert.Empty(
                await scope.ServiceProvider.GetRequiredService<LoadEffectiveTelemetryDestinations>()(
                    new(
                        TestPlatformDefaults.TenantId,
                        [new(ResourceTypeId.Create(TestTelemetryService.Unbindable), unbindable)])));

        var otherTenant = ObjectId.GenerateNewId().ToString();
        await host.SeedTenantAsync(otherTenant);
        using var other = Client(host, otherTenant);
        using var foreign = await other.PutAsJsonAsync(Bindings, Binding(service, 0, OptedOut));
        await AssertProblemAsync(foreign, HttpStatusCode.NotFound, "test-telemetry-service.not-found");
        var foreignGroup = await PlacementAsync(other);
        using var foreignDestination = await other.PutAsJsonAsync(
            $"{Defaults}/{foreignGroup.GroupId}",
            new { expectedRevision = 0, delivery = Input(destination) });
        await AssertProblemAsync(foreignDestination, HttpStatusCode.NotFound, "telemetry.destination-not-found");

        using var unknownGroup = await client.GetAsync($"{Defaults}/{ObjectId.GenerateNewId()}");
        await AssertProblemAsync(unknownGroup, HttpStatusCode.NotFound, "telemetry.resource-group-not-found");
        using var noDefault = await client.GetAsync($"{Defaults}/{placement.GroupId}");
        await AssertProblemAsync(noDefault, HttpStatusCode.NotFound, "telemetry.group-default-not-found");

        Assert.Empty(await EffectiveEventsAsync());
        Assert.Equal(
            0,
            await mongo.Database.GetCollection<BsonDocument>("TelemetryBindings").CountDocumentsAsync(_ => true));
    }

    [Fact]
    public async Task Routes_of_all_tenants_name_the_resources_and_signals_of_each_destination()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var byDefault = await DestinationAsync(client, placement, "default", Settings(placement.SecretId));
        var bound = await DestinationAsync(client, placement, "bound");
        await DestinationAsync(client, placement, "unused");
        var inherits = await RegisterServiceAsync(host, placement.GroupId);
        var binds = await RegisterServiceAsync(host, placement.GroupId);
        var optsOut = await RegisterServiceAsync(host, placement.GroupId);
        await RegisterServiceAsync(host, placement.GroupId, TestTelemetryService.Unbindable);
        await SetDefaultAsync(client, placement.GroupId, byDefault, 0);
        await SetAsync(client, binds, 0, To(bound));
        await SetAsync(client, optsOut, 0, OptedOut);

        var otherTenant = ObjectId.GenerateNewId().ToString();
        await host.SeedTenantAsync(otherTenant);
        using var other = Client(host, otherTenant);
        var otherPlacement = await PlacementAsync(other);
        var foreign = await DestinationAsync(other, otherPlacement, "foreign");
        await SetDefaultAsync(other, otherPlacement.GroupId, foreign, 0);

        var routes = await RoutesAsync();

        Assert.Equal(
            new[] { byDefault, bound }.Order(StringComparer.Ordinal),
            routes.Select(route => route.Destination.DestinationId).Order(StringComparer.Ordinal));
        Assert.All(
            routes,
            route =>
            {
                Assert.Equal(TestPlatformDefaults.TenantId, route.TenantId);
                Assert.Empty(route.MetricResourceIds);
                Assert.Equal(route.LogResourceIds.AsEnumerable(), route.TraceResourceIds);
            });
        var inherited = routes.Single(route => route.Destination.DestinationId == byDefault);
        Assert.Equal(inherits, Assert.Single(inherited.LogResourceIds));
        Assert.Equal(
            SecretValue,
            Assert.IsType<TelemetryDestinationCredentials>(inherited.Credentials.Value).Headers["authorization"]);
        Assert.Equal(
            binds,
            Assert.Single(routes.Single(route => route.Destination.DestinationId == bound).LogResourceIds));

        // A group without resources sends nothing; its first resource needs no change of the default.
        var later = await RegisterServiceAsync(host, otherPlacement.GroupId, tenantId: otherTenant);
        var added = Assert.Single(await RoutesAsync(), route => route.TenantId == otherTenant);
        Assert.Equal((foreign, later), (added.Destination.DestinationId, Assert.Single(added.LogResourceIds)));

        async Task<IReadOnlyList<TelemetryRoute>> RoutesAsync()
        {
            await using var scope = host.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<LoadTelemetryRoutes>()();
        }
    }

    private static object Input(string destinationId) => new
    {
        destinationId,
        signals = new { logs = true, metrics = false, traces = true },
    };

    private static object To(string destinationId) => new
    {
        kind = "Destination",
        destinationId,
        signals = new { logs = true, metrics = false, traces = true },
    };

    private static object Binding(
        string resourceId,
        long expectedRevision,
        object delivery,
        string resourceType = TestTelemetryService.Bindable) =>
        new { resourceType, resourceId, expectedRevision, delivery };

    private static string Query(string resourceId) =>
        $"{Bindings}?resourceType={Uri.EscapeDataString(TestTelemetryService.Bindable)}&resourceId={resourceId}";

    private static async Task<string> DestinationAsync(
        HttpClient client,
        TelemetryPlacement placement,
        string name,
        object? settings = null)
    {
        using var response = await client.PostAsJsonAsync(Route, Body(placement, settings ?? Settings(null), name));
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("id").GetString()!;
    }

    private static async Task<JsonElement> SetAsync(
        HttpClient client,
        string resourceId,
        long expectedRevision,
        object delivery)
    {
        using var response = await client.PutAsJsonAsync(Bindings, Binding(resourceId, expectedRevision, delivery));
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement;
    }

    private static async Task SetDefaultAsync(
        HttpClient client,
        string groupId,
        string destinationId,
        long expectedRevision)
    {
        using var response = await client.PutAsJsonAsync(
            $"{Defaults}/{groupId}",
            new { expectedRevision, delivery = Input(destinationId) });
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}");
        using var stored = await client.GetAsync($"{Defaults}/{groupId}");
        Assert.Contains(destinationId, await stored.Content.ReadAsStringAsync());
    }

    private static async Task<string?> EffectiveKindAsync(HttpClient client, string resourceId) =>
        (await client.GetFromJsonAsync<JsonElement>(Query(resourceId))).GetProperty("effective")
        .GetProperty("kind")
        .GetString();

    private static async Task<EffectiveTelemetryDelivery> ContractAsync(FeatureTestHost host, string resourceId)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var type = ResourceTypeId.Create(TestTelemetryService.Bindable);
        var answers = await scope.ServiceProvider.GetRequiredService<LoadEffectiveTelemetryDestinations>()(
            new(
                TestPlatformDefaults.TenantId,
                [new(type, resourceId), new(type, ObjectId.GenerateNewId().ToString())]));
        return Assert.Single(answers).Delivery;
    }

    private static async Task<(string DestinationId, TelemetryDeliverySource Source)> DeliveredAsync(
        FeatureTestHost host,
        string resourceId)
    {
        var delivered = Assert.IsType<TelemetryDelivered>(await ContractAsync(host, resourceId));
        Assert.Equal(new DeliveredTelemetrySignals(true, false, true), delivered.Signals);
        return (delivered.DestinationId, delivered.Source);
    }

    private async Task<List<string>> EffectiveEventsAsync() =>
    [
        .. (await setup.EventsAsync())
        .Where(message => message.EventType.Contains(EffectiveChanged, StringComparison.Ordinal))
        .Select(message => message.PayloadJson),
    ];

    private static async Task<string> AssertProblemAsync(
        HttpResponseMessage response,
        HttpStatusCode status,
        string code)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"{response.StatusCode}: {body}");
        Assert.Equal(code, JsonDocument.Parse(body).RootElement.GetProperty("code").GetString());
        return body;
    }
}
