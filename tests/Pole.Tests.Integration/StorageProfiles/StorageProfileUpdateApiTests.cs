// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.StorageProfiles.Domain;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.StorageProfiles;

/// <summary>What a platform administrator can and cannot change on an existing profile over HTTP.</summary>
[Collection(IntegrationTestCollection.Global3)]
public sealed class StorageProfileUpdateApiTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture)
{
    private const string Profile = "/api/v1/platform/storage/profiles/" + TestData.DefaultStorageProfileId;
    private const string SecondTargetId = "507f1f77bcf86cd799439097";

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");
    }

    [Theory]
    [InlineData("technicalName", "storage-" + TestData.DefaultStorageProfileId)]
    [InlineData("mediaType", "SSD")]
    [InlineData("performanceTier", "Standard")]
    public async Task Update_with_a_fixed_field_is_rejected_even_when_its_value_is_unchanged(
        string field,
        string value)
    {
        var body = UpdateBody("Renamed");
        body[field] = value;

        using var rejected = await Client.PutAsJsonAsync(Profile, body);
        body.Remove(field);
        using var accepted = await Client.PutAsJsonAsync(Profile, body);

        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
    }

    [Fact]
    public async Task Removing_a_mapping_that_a_placement_uses_is_a_conflict_that_names_the_target()
    {
        await Fixture.Database.GetCollection<StorageProfile>("StorageProfiles").UpdateOneAsync(
            profile => profile.Id == TestData.DefaultStorageProfileId,
            Builders<StorageProfile>.Update.Push(
                profile => profile.TargetMappings,
                StorageProfileTargetMapping.Create(SecondTargetId, "fast")));
        await Fixture.Database.GetCollection<BsonDocument>("ResourceDeployments").InsertOneAsync(
            new BsonDocument
            {
                ["ResolvedPlacement"] = new BsonDocument
                {
                    ["DeploymentTargetId"] = ObjectId.Parse(SecondTargetId),
                    ["Storage"] = new BsonDocument
                    {
                        ["StorageProfileId"] = ObjectId.Parse(TestData.DefaultStorageProfileId),
                    },
                },
            },
            new InsertOneOptions { BypassDocumentValidation = true });

        using var response = await Client.PutAsJsonAsync(Profile, UpdateBody("Standard"));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(
            "resource-deployments.storage-profile-targets-referenced",
            problem.GetProperty("code").GetString());
        Assert.Equal(
            SecondTargetId,
            Assert.Single(problem.GetProperty("deploymentTargetIds").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task One_target_listed_in_two_letter_cases_is_a_duplicate()
    {
        var body = UpdateBody("Standard");
        body["targetMappings"]!.AsArray().Add(
            new JsonObject
            {
                ["deploymentTargetId"] = TestData.DefaultDeploymentTargetId.ToUpperInvariant(),
                ["storageClassName"] = "fast",
            });

        using var response = await Client.PutAsJsonAsync(Profile, body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static JsonObject UpdateBody(string displayName) => new()
    {
        ["displayName"] = displayName,
        ["description"] = "Default test storage",
        ["isEnabled"] = true,
        ["isDefault"] = true,
        ["targetMappings"] = new JsonArray(
            new JsonObject
            {
                ["deploymentTargetId"] = TestData.DefaultDeploymentTargetId,
                ["storageClassName"] = "standard",
            }),
        ["allowedResourceTypes"] = new JsonArray("third-party/widget", "pole/postgresql"),
        ["tenantAccess"] = new JsonObject { ["mode"] = "AllTenants", ["tenantIds"] = new JsonArray() },
        ["sizeLimits"] = new JsonObject { ["minSizeGb"] = 1, ["maxSizeGb"] = 100 },
        ["revision"] = 1,
    };
}
