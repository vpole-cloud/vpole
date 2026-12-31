// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
using Pole.Features.Telemetry.Runtime;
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

        await SetDefaultAsync(client, placement.GroupId, first);
        Assert.Equal((first, TelemetryDeliverySource.ResourceGroup), await DeliveredAsync(host, service));
        await SetDefaultAsync(client, placement.GroupId, second);
        Assert.Equal((second, TelemetryDeliverySource.ResourceGroup), await DeliveredAsync(host, service));

        var bound = await SetAsync(client, service, To(first));
        Assert.Equal(1, bound.GetProperty("binding").GetProperty("revision").GetInt64());
        Assert.Equal((first, TelemetryDeliverySource.Resource), await DeliveredAsync(host, service));

        await SetAsync(client, service, OptedOut);
        Assert.Equal("OptedOut", await EffectiveKindAsync(client, service));
        Assert.IsType<TelemetryOptedOut>(await ContractAsync(host, service));

        using var removed = await client.DeleteAsync(Query(service));
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.Equal((second, TelemetryDeliverySource.ResourceGroup), await DeliveredAsync(host, service));

        using var noDefault = await client.DeleteAsync($"{Defaults}/{placement.GroupId}");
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
    public async Task Repeated_choices_change_nothing_and_an_old_version_is_refused()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var destination = await DestinationAsync(client, placement, "traces");
        var service = await RegisterServiceAsync(host, placement.GroupId);
        await SetAsync(client, service, To(destination));
        await SetDefaultAsync(client, placement.GroupId, destination);
        var old = await VersionsAsync(client, service, placement.GroupId);
        var other = await DestinationAsync(client, placement, "other");
        var audit = (await setup.AuditAsync()).Count;

        await SetAsync(client, service, To(destination));
        await SetDefaultAsync(client, placement.GroupId, destination);
        Assert.Equal(2, (await EffectiveEventsAsync()).Count);
        Assert.Equal(audit, (await setup.AuditAsync()).Count);

        await SetAsync(client, service, OptedOut);
        await SetDefaultAsync(client, placement.GroupId, other);
        await AssertOldVersionsRefusedAsync(client, service, placement.GroupId, old, Input(destination));
        Assert.Equal("OptedOut", await EffectiveKindAsync(client, service));

        var unbound = await RegisterServiceAsync(host, placement.GroupId);
        using var missing = await client.DeleteAsync(Query(unbound));
        await AssertProblemAsync(missing, HttpStatusCode.NotFound, "telemetry.binding-not-found");
    }

    [Fact]
    public async Task A_choice_that_was_made_again_refuses_the_version_of_the_removed_one()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var destination = await DestinationAsync(client, placement, "traces");
        var service = await RegisterServiceAsync(host, placement.GroupId);
        var group = $"{Defaults}/{placement.GroupId}";
        await SetAsync(client, service, To(destination));
        await SetDefaultAsync(client, placement.GroupId, destination);
        var old = await VersionsAsync(client, service, placement.GroupId);

        foreach (var (route, version) in new[] { (Query(service), old.Service), (group, old.Group) })
        {
            using var removed = await ChangeAsync(client, HttpMethod.Delete, route, ifMatch: version);
            Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        }

        await SetAsync(client, service, OptedOut);
        await SetDefaultAsync(client, placement.GroupId, destination);
        var current = await VersionsAsync(client, service, placement.GroupId);

        // Only the ID tells the two choices apart: both are at revision 1.
        Assert.EndsWith(".1\"", old.Service);
        Assert.EndsWith(".1\"", current.Service);
        Assert.EndsWith(".1\"", old.Group);
        Assert.EndsWith(".1\"", current.Group);
        await AssertOldVersionsRefusedAsync(client, service, placement.GroupId, old, Input(destination));
        Assert.Equal(current, await VersionsAsync(client, service, placement.GroupId));
    }

    [Fact]
    public async Task A_read_returns_a_version_also_when_nothing_is_chosen_yet()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var destination = await DestinationAsync(client, placement, "traces");
        var service = await RegisterServiceAsync(host, placement.GroupId);
        var group = $"{Defaults}/{placement.GroupId}";
        Assert.Equal(
            ($"\"{service}.0\"", $"\"{placement.GroupId}.0\""),
            await VersionsAsync(client, service, placement.GroupId));

        using var bound = await ChangeAsync(client, HttpMethod.Put, Bindings, Binding(service, To(destination)));
        using var defaulted = await ChangeAsync(client, HttpMethod.Put, group, new { delivery = Input(destination) });
        var bindingId = (await bound.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("binding")
            .GetProperty("id")
            .GetString();
        var defaultId = (await defaulted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
        Assert.NotEqual(service, bindingId);
        Assert.NotEqual(placement.GroupId, defaultId);
        var versions = ($"\"{bindingId}.1\"", $"\"{defaultId}.1\"");
        Assert.Equal(versions, (bound.Headers.ETag?.Tag, defaulted.Headers.ETag?.Tag));
        Assert.Equal(versions, await VersionsAsync(client, service, placement.GroupId));

        // The first choice is made, so its version is old now.
        await AssertOldVersionsRefusedAsync(
            client,
            service,
            placement.GroupId,
            ($"\"{service}.0\"", $"\"{placement.GroupId}.0\""),
            Input(destination));

        // Neither a missing group nor a group of another tenant answers with a version.
        using var missing = await client.GetAsync($"{Defaults}/{ObjectId.GenerateNewId()}");
        await AssertProblemAsync(missing, HttpStatusCode.NotFound, "telemetry.resource-group-not-found");
        Assert.Null(missing.Headers.ETag);
        var otherTenant = ObjectId.GenerateNewId().ToString();
        await host.SeedTenantAsync(otherTenant);
        using var other = Client(host, otherTenant);
        using var foreign = await other.GetAsync(group);
        await AssertProblemAsync(foreign, HttpStatusCode.NotFound, "telemetry.resource-group-not-found");
        Assert.Null(foreign.Headers.ETag);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("*", true)]
    [InlineData("unquoted", false)]
    [InlineData("W/{0}", false)]
    public async Task Only_a_missing_condition_changes_any_version(string? header, bool accepted)
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var destination = await DestinationAsync(client, placement, "traces");
        var service = await RegisterServiceAsync(host, placement.GroupId);
        await SetAsync(client, service, To(destination));
        await SetDefaultAsync(client, placement.GroupId, destination);
        var (bindingVersion, defaultVersion) = await VersionsAsync(client, service, placement.GroupId);
        var group = $"{Defaults}/{placement.GroupId}";

        foreach (var (method, route, body, version, success) in new (HttpMethod, string, object?, string, HttpStatusCode
                     )[]
                     {
                         (HttpMethod.Put, Bindings, Binding(service, OptedOut), bindingVersion, HttpStatusCode.OK),
                         (HttpMethod.Delete, Query(service), null, bindingVersion, HttpStatusCode.NoContent),
                         (HttpMethod.Put, group, new { delivery = Input(destination) }, defaultVersion,
                             HttpStatusCode.OK),
                         (HttpMethod.Delete, group, null, defaultVersion, HttpStatusCode.NoContent),
                     })
        {
            using var response = await ChangeAsync(
                client,
                method,
                route,
                body,
                header?.Replace("{0}", version, StringComparison.Ordinal));
            Assert.Equal(accepted ? success : HttpStatusCode.PreconditionFailed, response.StatusCode);
        }
    }

    [Fact]
    public async Task A_condition_in_the_body_is_refused_and_not_ignored()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var destination = await DestinationAsync(client, placement, "traces");
        var service = await RegisterServiceAsync(host, placement.GroupId);
        const string resourceType = TestTelemetryService.Bindable;

        using var binding = await client.PutAsJsonAsync(
            Bindings,
            new { resourceType, resourceId = service, expectedRevision = 1, delivery = OptedOut });
        using var groupDefault = await client.PutAsJsonAsync(
            $"{Defaults}/{placement.GroupId}",
            new { expectedRevision = 1, delivery = Input(destination) });

        Assert.Equal(HttpStatusCode.BadRequest, binding.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, groupDefault.StatusCode);
        Assert.Equal("NotConfigured", await EffectiveKindAsync(client, service));
    }

    [Fact]
    public async Task A_binding_that_Git_manages_cannot_be_changed_or_removed()
    {
        await using var host = await setup.StartAsync(gitOwns: kind => kind == "TelemetryBinding");
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var service = await RegisterServiceAsync(host, placement.GroupId);
        await SetAsync(client, service, OptedOut);
        var destination = await DestinationAsync(client, placement, "traces");

        using var changed = await client.PutAsJsonAsync(Bindings, Binding(service, To(destination)));
        await AssertProblemAsync(changed, HttpStatusCode.Conflict, "telemetry.git-owned");
        using var removed = await client.DeleteAsync(Query(service));
        await AssertProblemAsync(removed, HttpStatusCode.Conflict, "telemetry.git-owned");

        Assert.Equal("OptedOut", await EffectiveKindAsync(client, service));
    }

    [Fact]
    public async Task Concurrent_first_choices_have_one_winner()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var first = await DestinationAsync(client, placement, "first");
        var second = await DestinationAsync(client, placement, "second");
        var service = await RegisterServiceAsync(host, placement.GroupId);
        var none = await VersionsAsync(client, service, placement.GroupId);

        await AssertOneWinnerAsync(index => ChangeAsync(
            client,
            HttpMethod.Put,
            Bindings,
            Binding(service, index % 2 == 0 ? To(first) : OptedOut),
            none.Service));
        await AssertOneWinnerAsync(index => ChangeAsync(
            client,
            HttpMethod.Put,
            $"{Defaults}/{placement.GroupId}",
            new { delivery = Input(index % 2 == 0 ? first : second) },
            none.Group));
        Assert.Equal(2, (await EffectiveEventsAsync()).Count);

        static async Task AssertOneWinnerAsync(Func<int, Task<HttpResponseMessage>> choose)
        {
            var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(choose));
            Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK);
            Assert.Equal(3, responses.Count(response => response.StatusCode == HttpStatusCode.PreconditionFailed));
            foreach (var response in responses)
                response.Dispose();
        }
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

        await AssertInjectedFailureAsync(() => client.PutAsJsonAsync(Bindings, Binding(service, To(destination))));
        await AssertInjectedFailureAsync(() => client.PutAsJsonAsync(
            $"{Defaults}/{placement.GroupId}",
            new { delivery = Input(destination) }));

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

        await SetAsync(client, service, To(destination));
        await AssertInUseAsync();
        await SetAsync(client, service, OptedOut);
        await SetDefaultAsync(client, placement.GroupId, destination);
        await AssertInUseAsync();
        using var removed = await client.DeleteAsync($"{Defaults}/{placement.GroupId}");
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
            var binding = client.PutAsJsonAsync(Bindings, Binding(service, To(destination)));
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
        await SetAsync(client, service, To(destination));
        await SetAsync(client, kept, OptedOut);
        await SetDefaultAsync(client, placement.GroupId, destination);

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

    /// <summary>The console sends a pasted certificate with its line breaks. Without them no part of it is usable.</summary>
    [Fact]
    public async Task A_bundle_of_certificates_reaches_the_exporter_with_its_lines()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var bundle = $"{CertificatePem("CN=root")}\n{CertificatePem("CN=intermediate")}\n";
        var destination = await DestinationAsync(
            client,
            placement,
            "certificate",
            Settings(
                null,
                tls: new
                {
                    mode = "CustomCa",
                    certificate = new { secretId = await SecretAsync(client, "authority", bundle), key = "ca" },
                }));

        await using var scope = host.Services.CreateAsyncScope();
        var read = scope.ServiceProvider.GetRequiredService<ReadTelemetryDestinationCredentials>();
        var stored = Assert.IsType<TelemetryDestinationCredentials>(
                (await read(new(TestPlatformDefaults.TenantId, destination))).Value)
            .CertificateAuthority;

        Assert.Equal(bundle, stored);
        var used = new X509Certificate2Collection();
        used.ImportFromPem(TelemetryCredentialRules.NormalizeCertificateAuthority(stored));
        Assert.Equal(["CN=root", "CN=intermediate"], used.Select(certificate => certificate.Subject));
        Assert.Null(
            TelemetryCredentialRules.NormalizeCertificateAuthority(
                bundle.Replace("\n", "", StringComparison.Ordinal)));
        return;

        static string CertificatePem(string subject)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var certificate = new CertificateRequest(subject, key, HashAlgorithmName.SHA256)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            return certificate.ExportCertificatePem();
        }
    }

    [Fact]
    public async Task Changed_credentials_are_reported_for_every_reference_and_read_by_contract()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var other = await SecretAsync(client, "other");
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
            Binding(unbindable, To(destination), TestTelemetryService.Unbindable));
        await AssertProblemAsync(unsupported, HttpStatusCode.UnprocessableEntity, "telemetry.resource-unsupported");
        using var unknownType = await client.PutAsJsonAsync(
            Bindings,
            Binding(service, To(destination), "pole/unknown"));
        Assert.Equal(HttpStatusCode.BadRequest, unknownType.StatusCode);
        using var unknownResource = await client.PutAsJsonAsync(
            Bindings,
            Binding(ObjectId.GenerateNewId().ToString(), OptedOut));
        await AssertProblemAsync(unknownResource, HttpStatusCode.NotFound, "test-telemetry-service.not-found");
        using var unknownDestination = await client.PutAsJsonAsync(
            Bindings,
            Binding(service, To(ObjectId.GenerateNewId().ToString())));
        await AssertProblemAsync(unknownDestination, HttpStatusCode.NotFound, "telemetry.destination-not-found");
        using var noSignals = await client.PutAsJsonAsync(
            Bindings,
            Binding(
                service,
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
        using var foreign = await other.PutAsJsonAsync(Bindings, Binding(service, OptedOut));
        await AssertProblemAsync(foreign, HttpStatusCode.NotFound, "test-telemetry-service.not-found");
        var foreignGroup = await PlacementAsync(other);
        using var foreignDestination = await other.PutAsJsonAsync(
            $"{Defaults}/{foreignGroup.GroupId}",
            new { delivery = Input(destination) });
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
        await RegisterServiceAsync(host, placement.GroupId);
        var binds = await RegisterServiceAsync(host, placement.GroupId);
        var optsOut = await RegisterServiceAsync(host, placement.GroupId);
        await RegisterServiceAsync(host, placement.GroupId, TestTelemetryService.Unbindable);
        await SetDefaultAsync(client, placement.GroupId, byDefault);
        await SetAsync(client, binds, To(bound));
        await SetAsync(client, optsOut, OptedOut);

        var otherTenant = ObjectId.GenerateNewId().ToString();
        await host.SeedTenantAsync(otherTenant);
        using var other = Client(host, otherTenant);
        var otherPlacement = await PlacementAsync(other);
        var foreign = await DestinationAsync(other, otherPlacement, "foreign");
        await SetDefaultAsync(other, otherPlacement.GroupId, foreign);

        var routes = await RoutesAsync();

        Assert.Equal(
            new[] { byDefault, bound }.Order(StringComparer.Ordinal),
            routes.Destinations
                .Where(route => route.TenantId == TestPlatformDefaults.TenantId)
                .Select(route => route.Destination.DestinationId)
                .Order(StringComparer.Ordinal));
        Assert.All(
            routes.Destinations,
            route =>
            {
                Assert.Empty(route.MetricResourceIds);
                Assert.Empty(route.MetricGroupIds);
                Assert.Equal(route.LogResourceIds.AsEnumerable(), route.TraceResourceIds);
                Assert.Equal(route.LogGroupIds.AsEnumerable(), route.TraceGroupIds);
            });
        var ofGroup = routes.Destinations.Single(route => route.Destination.DestinationId == byDefault);
        Assert.Empty(ofGroup.LogResourceIds);
        Assert.Equal(placement.GroupId, Assert.Single(ofGroup.FollowedGroupIds));
        Assert.Equal(placement.GroupId, Assert.Single(ofGroup.LogGroupIds));
        Assert.Equal(
            SecretValue,
            Assert.IsType<TelemetryDestinationCredentials>(ofGroup.Credentials.Value).Headers["authorization"]);
        var ofService = routes.Destinations.Single(route => route.Destination.DestinationId == bound);
        Assert.Equal(binds, Assert.Single(ofService.LogResourceIds));
        Assert.Empty(ofService.LogGroupIds);
        Assert.Equal(
            new[] { binds, optsOut }.Order(StringComparer.Ordinal),
            routes.OwnChoiceResourceIds.Order(StringComparer.Ordinal));
        // The default counts before the group has a service.
        var ofOther = Assert.Single(routes.Destinations, route => route.TenantId == otherTenant);
        Assert.Equal(
            (foreign, otherPlacement.GroupId),
            (ofOther.Destination.DestinationId, Assert.Single(ofOther.LogGroupIds)));
        Assert.Empty(ofOther.FollowedGroupIds);
        // A service with its own choice does not follow the default.
        var apart = await RegisterServiceAsync(host, otherPlacement.GroupId, tenantId: otherTenant);
        await SetAsync(other, apart, OptedOut);
        Assert.Empty(
            (await RoutesAsync()).Destinations.Single(route => route.TenantId == otherTenant).FollowedGroupIds);
        // Its last pods may still run when it is no longer registered, so its choice counts until the binding goes.
        await UnregisterServiceAsync(host, otherPlacement.GroupId, apart, otherTenant);
        routes = await RoutesAsync();
        Assert.Contains(apart, routes.OwnChoiceResourceIds);

        // A service that follows its group changes nothing, so nobody's exporter is replaced for it.
        await RegisterServiceAsync(host, placement.GroupId);
        await RegisterServiceAsync(host, otherPlacement.GroupId, tenantId: otherTenant);
        var followed = await RoutesAsync();
        Assert.Equal(Text(routes), Text(followed));
        Assert.Equal(
            otherPlacement.GroupId,
            Assert.Single(followed.Destinations.Single(route => route.TenantId == otherTenant).FollowedGroupIds));

        // Without a default, only the services with their own destination are left. The other tenant keeps its own.
        using var removed = await client.DeleteAsync($"{Defaults}/{placement.GroupId}");
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        var without = await RoutesAsync();
        Assert.Equal([apart], without.OwnChoiceResourceIds);
        Assert.Equal(
            bound,
            Assert.Single(without.Destinations, route => route.TenantId == TestPlatformDefaults.TenantId)
                .Destination.DestinationId);

        static string Text(TelemetryRoutes routes) => JsonSerializer.Serialize(
            new
            {
                routes.OwnChoiceResourceIds,
                Destinations = routes.Destinations.Select(route => new
                {
                    route.Destination.DestinationId,
                    route.LogResourceIds,
                    route.MetricResourceIds,
                    route.TraceResourceIds,
                    route.LogGroupIds,
                    route.MetricGroupIds,
                    route.TraceGroupIds,
                }),
            });

        async Task<TelemetryRoutes> RoutesAsync()
        {
            await using var scope = host.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<LoadTelemetryRoutes>()();
        }
    }

    private static async Task<(string Service, string Group)> VersionsAsync(
        HttpClient client,
        string service,
        string groupId) => (await ETagAsync(client, Query(service)), await ETagAsync(client, $"{Defaults}/{groupId}"));

    private static async Task AssertOldVersionsRefusedAsync(
        HttpClient client,
        string service,
        string groupId,
        (string Service, string Group) old,
        object groupDelivery)
    {
        const string binding = "telemetry.binding-revision-changed";
        const string groupDefault = "telemetry.group-default-revision-changed";
        foreach (var (method, route, body, version, code) in new (HttpMethod, string, object?, string, string)[]
                 {
                     (HttpMethod.Put, Bindings, Binding(service, OptedOut), old.Service, binding),
                     (HttpMethod.Delete, Query(service), null, old.Service, binding),
                     (HttpMethod.Put, $"{Defaults}/{groupId}", new { delivery = groupDelivery }, old.Group,
                         groupDefault),
                     (HttpMethod.Delete, $"{Defaults}/{groupId}", null, old.Group, groupDefault),
                 })
        {
            using var response = await ChangeAsync(client, method, route, body, version);
            await AssertProblemAsync(response, HttpStatusCode.PreconditionFailed, code);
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
        object delivery,
        string resourceType = TestTelemetryService.Bindable) => new { resourceType, resourceId, delivery };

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
        object delivery)
    {
        using var response = await ChangeAsync(
            client,
            HttpMethod.Put,
            Bindings,
            Binding(resourceId, delivery),
            await ETagAsync(client, Query(resourceId)));
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement;
    }

    private static async Task SetDefaultAsync(
        HttpClient client,
        string groupId,
        string destinationId)
    {
        var route = $"{Defaults}/{groupId}";
        using var response = await ChangeAsync(
            client,
            HttpMethod.Put,
            route,
            new { delivery = Input(destinationId) },
            await ETagAsync(client, route));
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}");
        using var stored = await client.GetAsync(route);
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
