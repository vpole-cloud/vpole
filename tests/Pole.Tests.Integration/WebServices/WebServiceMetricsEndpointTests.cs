// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Telemetry.Application;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.WebServices.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.WebServices;

[Collection(IntegrationTestCollection.Global2)]
public sealed class WebServiceMetricsEndpointTests(
    MongoReplicaSetFixture fixture
) : MongoIntegrationTestBase(fixture)
{
    [Fact]
    public async Task Endpoints_follow_the_current_setting_and_stay_in_the_tenant()
    {
        await using var services = TestServiceProviderFactory.Create(Fixture);
        // The startup check, with the registrations of all service kinds.
        services.ValidateTelemetrySources();
        var provider = Assert.Single(services.GetServices<ITelemetryMetricsEndpointProvider>());
        var groupId = ObjectId.GenerateNewId().ToString();
        var with = WithMetrics(Data.SeedWebService(groupId, name: "with"));
        var without = Data.SeedWebService(groupId, name: "without");
        var foreign = WithMetrics(Data.SeedWebService(groupId, ObjectId.GenerateNewId().ToString(), "foreign"));
        await Database.WebServices().InsertManyAsync([with, without, foreign]);

        var found = await LoadAsync();
        Assert.Equal(new[] { with.Id, without.Id }.Order(), found.Keys.Order());
        Assert.Equal(new TelemetryMetricsEndpoint(null, "metrics", 9464, "/metrics"), Assert.Single(found[with.Id]));
        Assert.Empty(found[without.Id]);

        await Database.WebServices()
            .UpdateOneAsync(
                service => service.Id == with.Id,
                Builders<WebService>.Update.Set(
                    service => service.Spec.Metrics,
                    new WebServiceMetrics(9464, "/other")));
        Assert.Equal("/other", Assert.Single((await LoadAsync())[with.Id]).Path);

        Task<IReadOnlyDictionary<string, ImmutableArray<TelemetryMetricsEndpoint>>> LoadAsync() => provider.LoadAsync(
            Data.TenantId,
            [with.Id, without.Id, foreign.Id, ObjectId.GenerateNewId().ToString()]);
    }

    private static WebService WithMetrics(WebService service) => service with
    {
        Spec = service.Spec with { Metrics = new WebServiceMetrics(9464, WebServiceMetrics.DefaultPath) },
    };
}
