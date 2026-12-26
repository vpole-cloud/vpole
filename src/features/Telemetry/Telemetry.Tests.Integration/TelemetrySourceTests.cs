// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using Pole.Features.Telemetry.Application.Bindings;
using Pole.Features.Telemetry.Contracts;
using Pole.Testing;
using Pole.Workloads;
using Xunit;
using static Pole.Features.Telemetry.Tests.Integration.TelemetryTestSetup;

namespace Pole.Features.Telemetry.Tests.Integration;

/// <summary>Types of no feature work through their registration alone, with fixed endpoints and with settings.</summary>
[Collection(TelemetryMongoCollection.Collection)]
public sealed class TelemetrySourceTests(
    MongoReplicaSetFixture mongo
) : IAsyncLifetime
{
    private static readonly TelemetryMetricsEndpoint Setting = new(null, "metrics", 9464, "/first");
    private readonly TelemetryTestSetup setup = new(mongo);

    public Task InitializeAsync() => mongo.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Endpoints_come_from_the_registration_or_from_the_current_setting_of_the_resource()
    {
        await using var host = await setup.StartAsync();
        using var client = Client(host);
        var placement = await PlacementAsync(client);
        var service = await RegisterServiceAsync(host, placement.GroupId);
        var withSetting = await RegisterServiceAsync(
            host,
            placement.GroupId,
            TestTelemetryService.BindableWithSettings);
        var withoutSetting = await RegisterServiceAsync(
            host,
            placement.GroupId,
            TestTelemetryService.BindableWithSettings);
        var unbindable = await RegisterServiceAsync(host, placement.GroupId, TestTelemetryService.Unbindable);
        TelemetryResourceIdentity[] request =
        [
            Identity(TestTelemetryService.Bindable, service),
            Identity(TestTelemetryService.Bindable, service),
            Identity(TestTelemetryService.Bindable, ObjectId.GenerateNewId().ToString()),
            Identity(TestTelemetryService.BindableWithSettings, withSetting),
            Identity(TestTelemetryService.BindableWithSettings, withoutSetting),
            Identity(TestTelemetryService.BindableWithSettings, ObjectId.GenerateNewId().ToString()),
            Identity(TestTelemetryService.Unbindable, unbindable),
        ];

        setup.MetricsSettings[withSetting] = Setting;
        var answers = await LoadAsync(host, TestPlatformDefaults.TenantId, request);
        Assert.Equal(3, answers.Count);
        Assert.Equal([TestTelemetryService.Endpoint], answers[service]);
        Assert.Equal([Setting], answers[withSetting]);
        Assert.Empty(answers[withoutSetting]);

        setup.MetricsSettings[withSetting] = Setting with { Path = "/second" };
        Assert.Equal(
            [Setting with { Path = "/second" }],
            (await LoadAsync(host, TestPlatformDefaults.TenantId, request))[withSetting]);

        // The registry decides which resources a tenant has, whatever a provider answers.
        var otherTenant = ObjectId.GenerateNewId().ToString();
        await host.SeedTenantAsync(otherTenant);
        Assert.Empty(await LoadAsync(host, otherTenant, request));
        Assert.Empty(await LoadAsync(host, TestPlatformDefaults.TenantId, []));
    }

    [Fact]
    public void Repeated_and_incomplete_registrations_are_rejected()
    {
        var fixedType = TestTelemetryService.Resource;
        var perResource = TestTelemetryService.PerResource;
        var provider = new TestMetricsSettings();
        _ = new BindableTelemetryResources([fixedType, perResource], [provider]);

        AssertRejected(
            [fixedType, fixedType with { DeclarationKind = "Other" }],
            [],
            $"telemetry resource type '{fixedType.ResourceType.Value}'");
        AssertRejected(
            [fixedType, fixedType with { ResourceType = perResource.ResourceType }],
            [],
            "telemetry declaration kind 'TestService'");
        AssertRejected([perResource], [provider, provider], $"provider of type '{perResource.ResourceType.Value}'");
        AssertRejected([perResource], [], $"'{perResource.ResourceType.Value}' has metrics endpoints per resource");
        AssertRejected([fixedType], [provider], $"endpoints of '{perResource.ResourceType.Value}'");
    }

    private static void AssertRejected(
        BindableTelemetryResource[] resources,
        ITelemetryMetricsEndpointProvider[] providers,
        string expected) => Assert.Contains(
        expected,
        Assert.Throws<InvalidOperationException>(() => new BindableTelemetryResources(resources, providers)).Message,
        StringComparison.Ordinal);

    private static TelemetryResourceIdentity Identity(string type, string id) => new(ResourceTypeId.Create(type), id);

    private static async Task<Dictionary<string, TelemetryMetricsEndpoint[]>> LoadAsync(
        FeatureTestHost host,
        string tenantId,
        IReadOnlyCollection<TelemetryResourceIdentity> resources)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var answers = await scope.ServiceProvider.GetRequiredService<LoadTelemetryMetricsEndpoints>()(
            new(tenantId, resources));
        return answers.ToDictionary(answer => answer.Resource.ResourceId, answer => answer.Endpoints.ToArray());
    }
}
