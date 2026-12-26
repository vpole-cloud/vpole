// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Driver;
using Pole.Features.ComputeProfiles.Application.Bootstrap;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.DeploymentTargets.Application.Bootstrap;
using Pole.Features.DeploymentTargets.Application.Catalog;
using Pole.Features.DeploymentTargets.Application.References;
using Pole.Features.DeploymentTargets.Application.Common;
using Pole.Features.DeploymentTargets.Application.Endpoints;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Tests.Integration.DeploymentTargets;
using Pole.Tests.Integration.GitOps;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.ComputeProfiles;

/// <summary>With bootstrap turned off, an administrator connects the cluster through the running API.</summary>
[Collection(IntegrationTestCollection.Global4)]
public sealed class DefaultComputeProfileWithoutClusterTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture, IntegrationSchemaProfile.Catalogs)
{
    private const string Route = "/api/v1/platform/deployment-targets/";
    private const string CatalogChanged = "pole.deployment-targets/v1/deployment-target-catalog-changed";

    private IMongoCollection<ComputeProfile> Profiles =>
        Fixture.Database.GetCollection<ComputeProfile>("ComputeProfiles");

    protected override void ConfigureTestServices(IServiceCollection services)
    {
        NamedCatalogTestData.UseStoredDeploymentTargets(services);
        services.RemoveAll<LookupDefaultDeploymentTarget>();
        services.AddScoped<LookupDefaultDeploymentTarget>(provider =>
            provider.GetRequiredService<MongoLookupDefaultDeploymentTarget>().InvokeAsync);
        services.RemoveAll<ApplyDeploymentTargetReferenceChanges>();
        services.AddScoped<ApplyDeploymentTargetReferenceChanges>(provider =>
            provider.GetRequiredService<MongoApplyDeploymentTargetReferenceChanges>().InvokeAsync);
    }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await Fixture.DbContext.RemoveDeploymentTargetAsync();
        await Profiles.DeleteManyAsync(_ => true);
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");
    }

    [Fact]
    public async Task The_server_starts_and_the_profile_comes_with_the_cluster()
    {
        await StartAsync();

        Assert.False(
            (await Client.GetFromJsonAsync<JsonElement>("/api/v1/cluster")).GetProperty("acceptsWorkloads")
            .GetBoolean());
        Assert.Empty(await ProfilesAsync());

        var target = await ConnectAsync();
        Assert.Equal(1, await Fixture.DbContext.CountOutboxMessagesAsync(null, CatalogChanged));
        await DeliverAsync();

        var profile = Assert.Single(await ProfilesAsync());
        Assert.True(profile.IsDefault);
        Assert.Equal(target.Id, Assert.Single(profile.TargetMappings).DeploymentTargetId);

        // The same event again, one of another change, and a restart add nothing.
        await DeliverAsync();
        await StartAsync();
        Assert.Equal(profile.Id, Assert.Single(await ProfilesAsync()).Id);
    }

    [Fact]
    public async Task A_restart_before_the_event_arrives_creates_the_profile_once()
    {
        await ConnectAsync();
        await StartAsync();
        await DeliverAsync();

        Assert.True(Assert.Single(await ProfilesAsync()).IsDefault);
    }

    [Fact]
    public async Task Requests_and_replicas_at_once_end_with_one_cluster_and_one_profile()
    {
        var answers = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => PostAsync(acceptsWorkloads: true)));
        Assert.Equal(
            [HttpStatusCode.Created, HttpStatusCode.Conflict],
            answers.Select(answer => answer.StatusCode).Order());

        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => DeliverAsync()));

        var profile = Assert.Single(await ProfilesAsync());
        Assert.True(profile.IsDefault);
        Assert.Equal(1, profile.Revision);
        Assert.Equal(
            1,
            await Fixture.DbContext.DeploymentTargetReferences.CountDocumentsAsync(reference =>
                reference.OwnerId == profile.Id));
    }

    [Fact]
    public async Task An_event_without_a_cluster_does_nothing()
    {
        await DeliverAsync();
        Assert.Empty(await ProfilesAsync());
    }

    [Fact]
    public async Task A_cluster_that_takes_no_workloads_gets_the_profile_when_it_does()
    {
        var target = await ConnectAsync(acceptsWorkloads: false);
        await DeliverAsync();
        await StartAsync();
        Assert.Empty(await ProfilesAsync());

        using var updated = await Client.PutAsJsonAsync(
            Route + target.Id,
            new UpdateDeploymentTargetRequestBody(
                target.DisplayName,
                Enabled: true,
                AcceptsWorkloads: true,
                target.WorkloadConfiguration.ToRequestBody(),
                target.Revision));
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal(2, await Fixture.DbContext.CountOutboxMessagesAsync(null, CatalogChanged));
        await DeliverAsync();
        Assert.True(Assert.Single(await ProfilesAsync()).IsDefault);
    }

    [Fact]
    public async Task A_profile_of_an_administrator_with_the_same_name_ends_neither_the_consumer_nor_the_start()
    {
        var target = await ConnectAsync();
        var named = TestData.SeedComputeProfile() with
        {
            TechnicalName = "default",
            IsDefault = false,
            TargetMappings = [ComputeProfileTargetMapping.Create(target.Id)],
        };
        await Profiles.InsertOneAsync(named);

        await DeliverAsync();
        await StartAsync();

        var only = Assert.Single(await ProfilesAsync());
        Assert.Equal(named.Id, only.Id);
        Assert.False(only.IsDefault);
    }

    private Task<List<ComputeProfile>> ProfilesAsync() => Profiles.Find(_ => true).ToListAsync();

    private Task DeliverAsync() =>
        new CreateDefaultComputeProfileConsumer(ApiServices.GetRequiredService<BootstrapComputeProfiles>())
            .HandleAsync();

    private Task<HttpResponseMessage> PostAsync(bool acceptsWorkloads) => Client.PostAsJsonAsync(
        Route,
        DeploymentTargetApiTests.CreateBody(
                "Cluster one",
                "https://cluster-one.test:6443",
                DeploymentTargetApiTests.CreateCertificateAuthorityData(),
                "eyJhbGciOiJSUzI1NiJ9.deployment-target-token") with
            {
                AcceptsWorkloads = acceptsWorkloads,
            });

    private async Task<DeploymentTargetDto> ConnectAsync(bool acceptsWorkloads = true)
    {
        using var response = await PostAsync(acceptsWorkloads);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return Assert.IsType<DeploymentTargetDto>(await response.Content.ReadFromJsonAsync<DeploymentTargetDto>());
    }

    /// <summary>What the server does at every start, see Program.cs.</summary>
    private async Task StartAsync()
    {
        await ApiServices.GetRequiredService<BootstrapDeploymentTargets>()();
        await ApiServices.GetRequiredService<BootstrapComputeProfiles>()();
    }
}
