// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Driver;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Platform.Hosting;
using Pole.Database;
using Pole.Features.Audit.Domain;
using Pole.Features.Outbox.Contracts;
using Pole.Features.Outbox.Domain;
using Pole.Features.ResourceConnections.Application;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Telemetry.Application;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.Telemetry.Domain;
using Pole.Features.Telemetry.Events;
using Pole.Features.Telemetry.Migrations;
using Pole.Testing;
using Pole.Workloads;
using MongoDB.Bson;
using Xunit;

namespace Pole.Features.Telemetry.Tests.Integration;

[CollectionDefinition(Collection)]
public sealed class TelemetryMongoCollection : ICollectionFixture<MongoReplicaSetFixture>
{
    public const string Collection = "telemetry-mongo";
}

/// <summary>One group with its default isolation scope and one Secret, all created through the API.</summary>
internal sealed record TelemetryPlacement(
    string GroupId,
    string ScopeId,
    string SecretId
);

internal sealed class TelemetryTestSetup(
    MongoReplicaSetFixture mongo
)
{
    internal const string Route = "/api/v1/telemetry/destinations";
    internal const string SecretValue = "telemetry-private-value";

    internal IMongoCollection<TelemetryDestination> Destinations =>
        mongo.Database.GetCollection<TelemetryDestination>("TelemetryDestinations");

    internal async Task<FeatureTestHost> StartAsync(
        Func<TelemetryDestinationChange, bool>? failOutbox = null,
        Func<string, bool>? gitOwns = null,
        bool failEffectiveChanges = false,
        Action<IServiceCollection>? configure = null)
    {
        var host = await FeatureTestHost.StartAsync(
            new ConfigurationBuilder().Build(),
            typeof(TelemetryFeature).Assembly,
            typeof(TelemetryDestinationChangedEvent).Assembly,
            (services, _) => services.AddTelemetryFeature().AddResourceConnectionsFeature(),
            endpoints => endpoints.MapTelemetryEndpoints(),
            configureServices: services =>
            {
                services.AddTestDeploymentTargets();
                services.AddResourceGroupLocator<TestTelemetryService, TestTelemetryServiceLocator>(
                    TestTelemetryService.NotFound,
                    new NamedResourceType(
                        TestTelemetryService.Bindable,
                        TelemetryPermissions.BindingsRead,
                        TelemetryPermissions.BindingsWrite));
                services.AddResourceGroupLocator<OtherTestTelemetryService, OtherTestTelemetryServiceLocator>(
                    TestTelemetryService.NotFound,
                    new NamedResourceType(
                        TestTelemetryService.Unbindable,
                        TelemetryPermissions.BindingsRead,
                        TelemetryPermissions.BindingsWrite));
                services.AddSingleton(TestTelemetryService.Resource);
                services.AddScoped<InspectTelemetryCollector>(_ => _ => Task.FromResult(
                    new TelemetryCollectorStatus(
                        [TelemetryCollectorProblem.ChartNotInstalled],
                        "0.1.0",
                        null,
                        "test",
                        null,
                        null,
                        null,
                        DateTime.UnixEpoch)));
                services.AddSingleton(mongo.Client);
                services.AddSingleton(mongo.Database);
                services.AddFeatureMigrations("pole.telemetry", typeof(TelemetrySchemaMigration).Assembly);
                configure?.Invoke(services);
                if (gitOwns is not null)
                    GitOwnedResources.ReplaceIn(services, gitOwns);
                if (failOutbox is null && !failEffectiveChanges)
                    return;
                services.RemoveAll<StoreOutboxWrites>();
                services.AddSingleton<StoreOutboxWrites>(_ => async (
                    session, writes,
                    ct) =>
                {
                    await mongo.StoreOutboxWrites(session, writes, ct);
                    if (writes.Any(write => write.Event switch
                        {
                            TelemetryDestinationChangedEvent changed => failOutbox?.Invoke(changed.Change) == true,
                            EffectiveTelemetryDestinationChangedEvent => failEffectiveChanges,
                            _ => false,
                        }))
                        throw new InvalidOperationException("Injected transactional outbox failure.");
                });
            });
        await host.SeedTenantAsync();
        return host;
    }

    internal static HttpClient Client(FeatureTestHost host, string tenant = TestPlatformDefaults.TenantId)
    {
        var client = host.GetClient();
        client.DefaultRequestHeaders.Add(FeatureTestAuthentication.UserHeader, TestPlatformDefaults.UserId);
        client.DefaultRequestHeaders.Add(TenantHeaders.TenantId, tenant);
        return client;
    }

    /// <summary>The test server rethrows an unhandled exception; a real host answers 500.</summary>
    /// <summary>The version that a read of a choice returns, also when there is none yet.</summary>
    internal static async Task<string> ETagAsync(HttpClient client, string route)
    {
        using var response = await client.GetAsync(route);
        return Assert.IsType<EntityTagHeaderValue>(response.Headers.ETag).Tag;
    }

    /// <summary>Sends a change; without <paramref name="ifMatch" /> it has no condition.</summary>
    internal static async Task<HttpResponseMessage> ChangeAsync(
        HttpClient client,
        HttpMethod method,
        string route,
        object? body = null,
        string? ifMatch = null)
    {
        using var request = new HttpRequestMessage(method, route);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        if (ifMatch is not null)
            Assert.True(request.Headers.TryAddWithoutValidation("If-Match", ifMatch));
        return await client.SendAsync(request);
    }

    internal static async Task AssertInjectedFailureAsync(Func<Task<HttpResponseMessage>> send)
    {
        try
        {
            using var response = await send();
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        }
        catch (InvalidOperationException error)
        {
            Assert.Equal("Injected transactional outbox failure.", error.Message);
        }
    }

    internal static async Task<TelemetryPlacement> PlacementAsync(HttpClient client)
    {
        using var response = await client.PostAsJsonAsync(
            "/api/v1/resource-groups/",
            new { name = "telemetry-tests", description = "", tags = Array.Empty<string>() });
        response.EnsureSuccessStatusCode();
        var group = await response.Content.ReadFromJsonAsync<JsonElement>();
        var groupId = group.GetProperty("id").GetString()!;
        var scopeId = group.GetProperty("defaultIsolationScopeId").GetString()!;
        return new TelemetryPlacement(groupId, scopeId, await SecretAsync(client, "exporter"));
    }

    internal static async Task<string> SecretAsync(
        HttpClient client,
        string name,
        string ca = SecretValue)
    {
        using var response = await client.PostAsJsonAsync(
            "/api/v1/secrets/",
            new
            {
                resourceGroup = "telemetry-tests",
                name,
                purpose = "Telemetry credentials",
                values = new { token = SecretValue, other = SecretValue, ca },
            });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    internal static object Settings(
        string? secretId,
        string key = "token",
        string endpoint = "https://otlp.example",
        object? tls = null) => new
    {
        kind = "External",
        endpoint,
        protocol = "Grpc",
        headers = secretId is null ? [] : new[] { new { name = "Authorization", value = new { secretId, key } } },
        tls = tls ?? new { mode = "SystemTrust" },
    };

    internal static object Body(
        TelemetryPlacement placement,
        object settings,
        string name = "traces") => new
    {
        name,
        resourceGroupId = placement.GroupId,
        isolationScopeId = placement.ScopeId,
        settings,
    };

    /// <summary>Registers a resource in the group, as a feature does when it creates one.</summary>
    internal static async Task<string> RegisterServiceAsync(
        FeatureTestHost host,
        string groupId,
        string type = TestTelemetryService.Bindable,
        string tenantId = TestPlatformDefaults.TenantId)
    {
        var id = ObjectId.GenerateNewId().ToString();
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider
            .GetRequiredService<MongoRunTransaction>()
            .InvokeOutcomeAsync<bool>(async (transaction, ct) =>
            {
                var outcome = await scope.ServiceProvider
                    .GetRequiredService<IResourceRegistrar>()
                    .RegisterAsync(
                        new(tenantId, groupId, new(ResourceTypeId.Create(type), id, "service-" + id)),
                        transaction.Session,
                        ct);
                Assert.IsType<RegisteredResource>(outcome.Value);
                return transaction.Commit(true);
            });
        return id;
    }

    internal static async Task UnregisterServiceAsync(
        FeatureTestHost host,
        string groupId,
        string id,
        string tenantId)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider
            .GetRequiredService<MongoRunTransaction>()
            .InvokeOutcomeAsync<bool>(async (transaction, ct) =>
            {
                var outcome = await scope.ServiceProvider
                    .GetRequiredService<IResourceRegistrar>()
                    .UnregisterAsync(
                        new(tenantId, groupId, ResourceTypeId.Create(TestTelemetryService.Bindable), id),
                        transaction.Session,
                        ct);
                Assert.IsType<ResourceUnregistered>(outcome.Value);
                return transaction.Commit(true);
            });
    }

    /// <summary>Which of the requested keys the destination may read: all of them, or none.</summary>
    internal static async Task<bool> CanReadAsync(
        FeatureTestHost host,
        TelemetryPlacement placement,
        string destinationId,
        string secretId,
        params string[] keys)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var outcome = await scope.ServiceProvider.GetRequiredService<ReadConsumerSecretValues>()(
            new ConsumerSecretAccessRequest(
                TestPlatformDefaults.TenantId,
                placement.GroupId,
                placement.ScopeId,
                TelemetryResourceTypes.Destination,
                destinationId,
                secretId,
                [.. keys]),
            default);
        return outcome is ConsumerSecretValues;
    }

    internal async Task<IReadOnlyList<OutboxMessage>> EventsAsync() =>
    [
        .. (await mongo.Database.GetCollection<OutboxMessage>("OutboxMessages").Find(_ => true).ToListAsync())
        .Where(message => message.EventType.Contains("telemetry", StringComparison.OrdinalIgnoreCase))
        .OrderBy(message => message.OccurredAtUtc)
        .ThenBy(message => message.Id, StringComparer.Ordinal),
    ];

    internal async Task<IReadOnlyList<TenantAuditRecord>> AuditAsync() =>
    [
        .. (await mongo.Database.GetCollection<TenantAuditRecord>("TenantAuditRecords").Find(_ => true).ToListAsync())
        .Where(record => record.ActionId.StartsWith("pole/telemetry-", StringComparison.Ordinal))
        .OrderBy(record => record.OccurredAtUtc)
        .ThenBy(record => record.Id, StringComparer.Ordinal),
    ];
}
