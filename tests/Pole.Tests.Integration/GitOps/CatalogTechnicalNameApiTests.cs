// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.ComputeProfiles.Application.Common;
using Pole.Features.ComputeProfiles.Application.Endpoints;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.DeploymentTargets.Application.Admission;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Tests.Integration.ComputeProfiles;
using Pole.Tests.Integration.DeploymentTargets;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

[Collection(IntegrationTestCollection.Global4)]
public sealed class CatalogTechnicalNameApiTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture, IntegrationSchemaProfile.Catalogs)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private IMongoCollection<ComputeProfile> Profiles =>
        Fixture.Database.GetCollection<ComputeProfile>("ComputeProfiles");

    protected override void ConfigureTestServices(IServiceCollection services) =>
        NamedCatalogTestData.ConfigureIsolatedApi(services);

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await Fixture.PrepareNamedCatalogAsync();
    }

    private Task RemoveTheSeededTargetAsync(string catalog) => catalog == "deployment-targets"
        ? Fixture.DbContext.RemoveDeploymentTargetAsync()
        : Task.CompletedTask;

    private static string Root(string catalog) => $"/api/v1/platform/{catalog}/";


    // The object cast gives the heterogeneous conditional a type for serializer overload inference.
    internal static JsonObject Body(
        string catalog,
        string? name,
        string targetId = TestData.DefaultDeploymentTargetId) => JsonSerializer.SerializeToNode(
        catalog == "compute-profiles"
            ? (object)new CreateComputeProfileRequestBody(
                name!,
                "General purpose",
                "Profile",
                new ComputeResourceRequirementsRequestBody(
                    new ComputeResourceValuesRequestBody(250, 256),
                    new ComputeResourceValuesRequestBody(1000, 1024)),
                "Any",
                [],
                ["pole/web-service"],
                new ComputeProfileTenantAccessRequestBody("all-tenants", []),
                [new ComputeProfileTargetMappingRequestBody(targetId, [], [], [], [], null)],
                true,
                false)
            : DeploymentTargetApiTests.CreateBody(
                    "Target",
                    "https://" + (name ?? "missing") + ".test:6443",
                    DeploymentTargetApiTests.CreateCertificateAuthorityData(),
                    "synthetic-catalog-token") with
                {
                    TechnicalName = name!,
                },
        JsonOptions)!.AsObject();

    [Theory]
    [InlineData("compute-profiles", "missing")]
    [InlineData("deployment-targets", "missing")]
    [InlineData("compute-profiles", "null")]
    [InlineData("deployment-targets", "null")]
    [InlineData("compute-profiles", "empty")]
    [InlineData("deployment-targets", "empty")]
    [InlineData("compute-profiles", "invalid")]
    [InlineData("deployment-targets", "invalid")]
    public async Task Creation_requires_explicit_valid_technical_name_before_any_mutation(
        string catalog,
        string scenario)
    {
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");
        var body = Body(catalog, "valid-name");
        if (scenario == "missing")
            body.Remove("technicalName");
        else
            body["technicalName"] = scenario switch { "null" => null, "empty" => "", _ => "Not a technical name" };
        var before = await Fixture.DbContext.OutboxMessages.CountDocumentsAsync(Builders<OutboxMessage>.Filter.Empty);
        using var response = await Client.PostAsJsonAsync(Root(catalog), body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            before,
            await Fixture.DbContext.OutboxMessages.CountDocumentsAsync(Builders<OutboxMessage>.Filter.Empty));
    }

    [Theory]
    [InlineData("compute-profiles")]
    [InlineData("deployment-targets")]
    public async Task One_admin_create_request_sets_name_at_revision_one_and_assignment_route_is_removed(string catalog)
    {
        await RemoveTheSeededTargetAsync(catalog);
        var body = Body(catalog, "new-entry");
        Assert.Equal(HttpStatusCode.Forbidden, (await Client.PostAsJsonAsync(Root(catalog), body)).StatusCode);
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");
        using var created = await Client.PostAsJsonAsync(Root(catalog), body);
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var value = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("new-entry", value.GetProperty("technicalName").GetString());
        Assert.Equal(1, value.GetProperty("revision").GetInt64());
        var id = value.GetProperty("id").GetString();
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await Client.PutAsJsonAsync(
                Root(catalog) + id + "/technical-name",
                new { name = "renamed", expectedRevision = 1 })).StatusCode);
    }

    [Fact]
    public async Task Concurrent_duplicate_creation_returns_one_created_and_one_name_conflict()
    {
        const string catalog = "compute-profiles";
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");
        var first = Body(catalog, "unique-name");
        var second = Body(catalog, "other-name");
        second["technicalName"] = "unique-name";
        var responses = await Task.WhenAll(
            Client.PostAsJsonAsync(Root(catalog), first),
            Client.PostAsJsonAsync(Root(catalog), second));
        Assert.Single(responses, result => result.StatusCode == HttpStatusCode.Created);
        var conflict = Assert.Single(responses, result => result.StatusCode == HttpStatusCode.Conflict);
        Assert.Contains("technical-name-conflict", await conflict.Content.ReadAsStringAsync());
        foreach (var response in responses)
            response.Dispose();
    }

    [Theory]
    [InlineData("compute-profiles")]
    [InlineData("deployment-targets")]
    public async Task Normal_updates_preserve_technical_name_and_explicit_rename_is_rejected(string catalog)
    {
        await RemoveTheSeededTargetAsync(catalog);
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");
        var body = Body(catalog, "stable-name");
        using var created = await Client.PostAsJsonAsync(Root(catalog), body);
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var value = await created.Content.ReadFromJsonAsync<JsonElement>();
        var id = value.GetProperty("id").GetString();
        body.Remove("technicalName");
        body.Remove("connection");
        body.Remove("resources");
        body.Remove("architecture");
        body.Remove("extendedResources");
        body["revision"] = 1;
        body["displayName"] = "A new display label";
        using var updated = await Client.PutAsJsonAsync(Root(catalog) + id, body);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var result = await updated.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("stable-name", result.GetProperty("technicalName").GetString());
        Assert.Equal(2, result.GetProperty("revision").GetInt64());
        body["revision"] = 2;
        body["technicalName"] = "renamed";
        using var rejected = await Client.PutAsJsonAsync(Root(catalog) + id, body);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
    }

    [Fact]
    public async Task Compute_profile_name_resolves_to_its_identity_even_when_disabled()
    {
        await Fixture.PrepareNamedCatalogAsync();
        await Profiles.UpdateOneAsync(
            item => item.TechnicalName == NamedCatalogTestData.ProfileName,
            Builders<ComputeProfile>.Update.Set(item => item.IsEnabled, false));
        using var provider = TestServiceProviderFactory.Create(Fixture);
        using var scope = provider.CreateScope();
        var find = scope.ServiceProvider.GetRequiredService<FindComputeProfileId>();

        Assert.Equal(TestData.DefaultComputeProfileId, await find(NamedCatalogTestData.ProfileName));
        Assert.Null(await find("unknown"));
    }

    [Fact]
    public async Task Ambiguous_names_in_corrupted_catalogs_are_rejected_instead_of_choosing_a_match()
    {
        await Fixture.PrepareNamedCatalogAsync();
        using var provider = TestServiceProviderFactory.Create(Fixture);
        using var scope = provider.CreateScope();
        await Fixture.DbContext.AllowSeveralDeploymentTargetsAsync();
        await Fixture.DbContext.DeploymentTargets.Indexes.DropOneAsync("UX_DeploymentTargets_TechnicalName");
        await Fixture.DbContext.DeploymentTargets.InsertOneAsync(
            ComputeProfileTestData.CreateTarget() with
            {
                TechnicalName = NamedCatalogTestData.TargetName,
            });
        foreach (var alreadyRuns in new[] { false, true })
            Assert.Null(
                await scope.ServiceProvider
                    .GetRequiredService<MongoResolveOnlyDeploymentTarget>()
                    .InvokeAsync(
                        new OnlyDeploymentTargetRequest(
                            Data.TenantId,
                            ResourceTypeId.Create("pole/web-service"),
                            alreadyRuns),
                        default));
    }
}
