// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Driver;
using Pole.Features.DeploymentTargets.Domain;
using Pole.Features.StorageProfiles.Application.Discovery;
using Pole.Features.StorageProfiles.Application.Observation;
using Pole.Tests.Integration.GitOps;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.DeploymentTargets;

/// <summary>What already runs can change its profile or grow during a pause, so tenants still see the profiles.</summary>
[Collection(IntegrationTestCollection.Global4)]
public sealed class ProfileListsDuringPauseTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture, IntegrationSchemaProfile.Catalogs)
{
    private const string ComputeProfiles = "/api/v1/compute-profiles/available?resourceType=pole/redis";
    private const string StorageProfiles = "/api/v1/storage-profiles?resourceType=pole/redis";

    protected override void ConfigureTestServices(IServiceCollection services)
    {
        NamedCatalogTestData.ConfigureIsolatedApi(services);
        // As in production, only an enabled cluster can be asked for its storage classes.
        services.RemoveAll<DiscoverKubernetesStorageClassNames>();
        services.AddScoped<DiscoverKubernetesStorageClassNames>(provider => async (id, ct) =>
            await provider.GetRequiredService<StorageObservationContextLoader>().LoadAsync(id, ct) is null
                ? await provider.GetRequiredService<KubernetesDiscoverStorageClassNames>().InvokeAsync(id, ct)
                : await provider.GetRequiredService<TestStorageDiscoveryService>().GetStorageClassNamesAsync(id, ct));
    }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await Fixture.PrepareNamedCatalogAsync();
    }

    [Theory]
    [InlineData("turned off")]
    [InlineData("evidence missing")]
    public async Task Both_lists_keep_their_profiles(string cause)
    {
        var targets = Fixture.DbContext.DeploymentTargets;
        var target = await targets.Find(_ => true).SingleAsync();
        await targets.ReplaceOneAsync(
            item => item.Id == target.Id,
            cause == "turned off"
                ? target with { AcceptsWorkloads = false }
                : target with { Capabilities = DeploymentTargetCapabilities.Unknown(target.Connection.Version) });

        Assert.Equal(TestData.DefaultComputeProfileId, await OnlyProfileAsync(ComputeProfiles));
        Assert.Equal(NamedCatalogTestData.RedisStorageProfileId, await OnlyProfileAsync(StorageProfiles));
    }

    [Fact]
    public async Task A_disabled_cluster_cannot_be_asked_for_its_storage()
    {
        await Fixture.DbContext.DeploymentTargets.UpdateOneAsync(
            _ => true,
            Builders<DeploymentTarget>.Update.Set(target => target.Enabled, false));

        Assert.Equal(TestData.DefaultComputeProfileId, await OnlyProfileAsync(ComputeProfiles));
        using var response = await Client.GetAsync(StorageProfiles);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("storage-profiles.discovery-unavailable", problem.GetProperty("code").GetString());
    }

    private async Task<string?> OnlyProfileAsync(string route)
    {
        using var response = await Client.GetAsync(route);
        var json = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, json);
        using var profiles = JsonDocument.Parse(json);
        return Assert.Single(profiles.RootElement.EnumerateArray()).GetProperty("id").GetString();
    }
}
