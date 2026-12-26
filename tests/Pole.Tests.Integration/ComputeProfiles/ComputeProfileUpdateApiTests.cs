// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.ComputeProfiles.Application.Common;
using Pole.Features.ComputeProfiles.Application.Endpoints;
using Pole.Features.ComputeProfiles.Application.Validation;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Tests.Integration.DeploymentTargets;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.ComputeProfiles;

/// <summary>What a platform administrator can and cannot change on an existing profile over HTTP.</summary>
[Collection(IntegrationTestCollection.Global3)]
public sealed class ComputeProfileUpdateApiTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture)
{
    private const string Profiles = "/api/v1/platform/compute-profiles";
    private const string SecondTargetId = "507f1f77bcf86cd799439097";

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await Fixture.DbContext.DeploymentTargets.InsertOneAsync(TestData.SeedDeploymentTarget().AttestForTests());
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");
    }

    // Target mapping validation reaches the cluster and has its own tests.
    protected override void ConfigureTestServices(IServiceCollection services)
    {
        services.RemoveAll<ValidateComputeProfileTargetMappings>();
        services.AddSingleton<ValidateComputeProfileTargetMappings>((
            _, _,
            _) => Task.FromResult<ValidateComputeProfileTargetMappingsOutcome>(
            new ComputeProfileTargetMappingsValid()));
    }

    [Theory]
    [InlineData("technicalName")]
    [InlineData("resources")]
    [InlineData("architecture")]
    [InlineData("extendedResources")]
    public async Task Update_with_a_fixed_field_is_rejected_even_when_its_value_is_unchanged(string field)
    {
        var created = await CreateAsync();
        var body = UpdateBody(created);
        body["displayName"] = "Renamed";
        body[field] = created[field]!.DeepClone();

        using var response = await Client.PutAsJsonAsync($"{Profiles}/{created["id"]}", body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Fixed values", (await LoadAsync(created)).DisplayName);
    }

    [Fact]
    public async Task Update_with_a_changed_mapping_is_rejected()
    {
        var created = await CreateAsync();
        var body = UpdateBody(created);
        body["targetMappings"]![0]!["runtimeClassName"] = "kata";

        using var response = await Client.PutAsJsonAsync($"{Profiles}/{created["id"]}", body);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("compute-profiles.target-mappings.invalid", problem.GetProperty("code").GetString());
        Assert.Contains(
            TestData.DefaultDeploymentTargetId,
            problem.GetProperty("errors").GetProperty("TargetMappings")[0].GetString(),
            StringComparison.Ordinal);
        Assert.Null(Assert.Single((await LoadAsync(created)).TargetMappings).RuntimeClassName);
    }

    [Fact]
    public async Task Update_adds_a_mapping_and_removes_it_only_while_no_placement_uses_it()
    {
        await Fixture.DbContext.AllowSeveralDeploymentTargetsAsync();
        await Fixture.DbContext.DeploymentTargets.InsertOneAsync(ComputeProfileTestData.CreateTarget(SecondTargetId));
        var created = await CreateAsync();
        var body = UpdateBody(created);
        body["targetMappings"]!.AsArray().Add(Mapping(SecondTargetId));
        using var added = await Client.PutAsJsonAsync($"{Profiles}/{created["id"]}", body);
        Assert.Equal(HttpStatusCode.OK, added.StatusCode);

        var deployments = Fixture.Database.GetCollection<BsonDocument>("ResourceDeployments");
        var placement = new BsonDocument
        {
            ["ResolvedPlacement"] = new BsonDocument
            {
                ["DeploymentTargetId"] = ObjectId.Parse(SecondTargetId),
                ["Compute"] = new BsonDocument
                    { ["ComputeProfileId"] = ObjectId.Parse(created["id"]!.GetValue<string>()) },
            },
        };
        await deployments.InsertOneAsync(placement, new InsertOneOptions { BypassDocumentValidation = true });
        body = UpdateBody(created);
        body["revision"] = 2;

        using var used = await Client.PutAsJsonAsync($"{Profiles}/{created["id"]}", body);
        Assert.Equal(HttpStatusCode.Conflict, used.StatusCode);
        var problem = await used.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(
            "resource-deployments.compute-profile-targets-referenced",
            problem.GetProperty("code").GetString());
        Assert.Equal(
            SecondTargetId,
            Assert.Single(problem.GetProperty("deploymentTargetIds").EnumerateArray()).GetString());

        await deployments.DeleteManyAsync(Builders<BsonDocument>.Filter.Empty);
        using var unused = await Client.PutAsJsonAsync($"{Profiles}/{created["id"]}", body);
        Assert.Equal(HttpStatusCode.OK, unused.StatusCode);
        Assert.Equal(
            TestData.DefaultDeploymentTargetId,
            Assert.Single((await LoadAsync(created)).TargetMappings).DeploymentTargetId);
    }

    [Fact]
    public async Task One_target_listed_in_two_letter_cases_is_a_duplicate()
    {
        var created = await CreateAsync();
        var body = UpdateBody(created);
        body["targetMappings"] = new JsonArray(
            Mapping(TestData.DefaultDeploymentTargetId),
            Mapping(TestData.DefaultDeploymentTargetId.ToUpperInvariant()));

        using var response = await Client.PutAsJsonAsync($"{Profiles}/{created["id"]}", body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Single((await LoadAsync(created)).TargetMappings);
    }

    private async Task<JsonObject> CreateAsync()
    {
        using var response = await Client.PostAsJsonAsync(
            Profiles,
            new CreateComputeProfileRequestBody(
                "fixed-values",
                "Fixed values",
                "",
                new ComputeResourceRequirementsRequestBody(
                    new ComputeResourceValuesRequestBody(250, 256),
                    new ComputeResourceValuesRequestBody(1000, 1024)),
                "Any",
                [],
                ["pole/web-service"],
                new ComputeProfileTenantAccessRequestBody("all-tenants", []),
                [new ComputeProfileTargetMappingRequestBody(TestData.DefaultDeploymentTargetId, [], [], [], [], null)],
                IsEnabled: true,
                IsDefault: false));
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    private Task<ComputeProfile> LoadAsync(JsonObject created)
    {
        var id = created["id"]!.GetValue<string>();
        return Fixture.Database
            .GetCollection<ComputeProfile>("ComputeProfiles")
            .Find(profile => profile.Id == id)
            .SingleAsync();
    }

    private static JsonObject UpdateBody(JsonObject created) => new()
    {
        ["displayName"] = "Fixed values",
        ["description"] = "",
        ["allowedResourceTypes"] = created["allowedResourceTypes"]!.DeepClone(),
        ["tenantAccess"] = new JsonObject { ["kind"] = "all-tenants", ["tenantIds"] = new JsonArray() },
        ["targetMappings"] = new JsonArray(Mapping(TestData.DefaultDeploymentTargetId)),
        ["isEnabled"] = true,
        ["isDefault"] = false,
        ["revision"] = created["revision"]!.DeepClone(),
    };

    private static JsonObject Mapping(string targetId) => new()
    {
        ["deploymentTargetId"] = targetId,
        ["nodeSelector"] = new JsonArray(),
        ["requiredNodeAffinity"] = new JsonArray(),
        ["preferredNodeAffinity"] = new JsonArray(),
        ["tolerations"] = new JsonArray(),
        ["runtimeClassName"] = null,
    };
}
