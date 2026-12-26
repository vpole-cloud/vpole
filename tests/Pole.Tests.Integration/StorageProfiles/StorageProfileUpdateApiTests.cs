// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.StorageProfiles.Domain;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.StorageProfiles;

/// <summary>What a platform administrator can and cannot change or delete on an existing profile over HTTP.</summary>
[Collection(IntegrationTestCollection.Global3)]
public sealed class StorageProfileUpdateApiTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture)
{
    private const string Profiles = "/api/v1/platform/storage/profiles";
    private const string Profile = Profiles + "/" + TestData.DefaultStorageProfileId;
    private const string SecondTargetId = "507f1f77bcf86cd799439097";
    private bool _refuseTargetReferences;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");
    }

    protected override void ConfigureTestServices(IServiceCollection services)
    {
        services.RemoveAll<ApplyDeploymentTargetReferenceChanges>();
        services.AddSingleton<ApplyDeploymentTargetReferenceChanges>((
            request, _,
            _) => Task.FromResult<ApplyDeploymentTargetReferenceChangesOutcome>(
            _refuseTargetReferences
                ? new DeploymentTargetReferenceChangeRejected(
                    request.Owner,
                    [.. request.AddedDeploymentTargetIds, .. request.RemovedDeploymentTargetIds])
                : new DeploymentTargetReferencesChanged()));
    }

    [Theory]
    [InlineData("technicalName", "storage-" + TestData.DefaultStorageProfileId)]
    [InlineData("mediaType", "SSD")]
    [InlineData("performanceTier", "Standard")]
    public async Task Update_with_a_fixed_field_is_rejected_even_when_its_value_is_unchanged(string field, string value)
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
        await Fixture.Database
            .GetCollection<StorageProfile>("StorageProfiles")
            .UpdateOneAsync(
                profile => profile.Id == TestData.DefaultStorageProfileId,
                Builders<StorageProfile>.Update.Push(
                    profile => profile.TargetMappings,
                    StorageProfileTargetMapping.Create(SecondTargetId, "fast")));
        await Fixture.Database
            .GetCollection<BsonDocument>("ResourceDeployments")
            .InsertOneAsync(Placement(SecondTargetId), new InsertOneOptions { BypassDocumentValidation = true });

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
    public async Task A_refused_target_reference_is_the_same_conflict_for_every_change()
    {
        var profiles = Fixture.Database.GetCollection<StorageProfile>("StorageProfiles");
        var create = UpdateBody("Refused");
        create.Remove("revision");
        create["technicalName"] = "refused";
        create["mediaType"] = "SSD";
        create["performanceTier"] = "Standard";
        create["isDefault"] = false;
        await profiles.UpdateOneAsync(
            profile => profile.Id == TestData.DefaultStorageProfileId,
            Builders<StorageProfile>.Update.Push(
                profile => profile.TargetMappings,
                StorageProfileTargetMapping.Create(SecondTargetId, "fast")));
        _refuseTargetReferences = true;

        using var created = await Client.PostAsJsonAsync(Profiles, create);
        using var updated = await Client.PutAsJsonAsync(Profile, UpdateBody("Refused"));
        await profiles.UpdateOneAsync(
            profile => profile.Id == TestData.DefaultStorageProfileId,
            Builders<StorageProfile>.Update.Set(profile => profile.IsDefault, false));
        using var deleted = await Client.DeleteAsync(Profile + "?revision=1");

        await AssertRefusedAsync(created, TestData.DefaultDeploymentTargetId);
        await AssertRefusedAsync(updated, SecondTargetId);
        await AssertRefusedAsync(deleted, TestData.DefaultDeploymentTargetId, SecondTargetId);
        var stored = Assert.Single(await profiles.Find(Builders<StorageProfile>.Filter.Empty).ToListAsync());
        Assert.Equal(1, stored.Revision);
        Assert.Equal(2, stored.TargetMappings.Count);

        static async Task AssertRefusedAsync(HttpResponseMessage response, params string[] targetIds)
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("deployment-targets.reference-change-rejected", problem.GetProperty("code").GetString());
            Assert.Equal("storage-profile", problem.GetProperty("ownerType").GetString());
            Assert.Equal(
                targetIds,
                problem.GetProperty("deploymentTargetIds").EnumerateArray().Select(id => id.GetString()));
        }
    }

    [Fact]
    public async Task Deletion_reports_the_default_a_used_profile_and_success()
    {
        var profiles = Fixture.Database.GetCollection<StorageProfile>("StorageProfiles");
        using var isDefault = await Client.DeleteAsync(Profile + "?revision=1");
        await profiles.UpdateOneAsync(
            profile => profile.Id == TestData.DefaultStorageProfileId,
            Builders<StorageProfile>.Update.Set(profile => profile.IsDefault, false));
        var deployments = Fixture.Database.GetCollection<BsonDocument>("ResourceDeployments");
        await deployments.InsertOneAsync(
            Placement(TestData.DefaultDeploymentTargetId),
            new InsertOneOptions { BypassDocumentValidation = true });
        using var used = await Client.DeleteAsync(Profile + "?revision=1");
        await deployments.DeleteManyAsync(Builders<BsonDocument>.Filter.Empty);
        using var deleted = await Client.DeleteAsync(Profile + "?revision=1");

        Assert.Equal(HttpStatusCode.Conflict, isDefault.StatusCode);
        Assert.Equal("storage-profiles.default-delete-forbidden", await CodeAsync(isDefault));
        Assert.Equal(HttpStatusCode.Conflict, used.StatusCode);
        Assert.Equal("resource-deployments.storage-profile-referenced", await CodeAsync(used));
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.False(await profiles.Find(profile => profile.Id == TestData.DefaultStorageProfileId).AnyAsync());

        static async Task<string?> CodeAsync(HttpResponseMessage response) =>
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString();
    }

    [Fact]
    public async Task One_target_listed_in_two_letter_cases_is_a_duplicate()
    {
        var body = UpdateBody("Standard");
        body["targetMappings"]!.AsArray()
            .Add(
                new JsonObject
                {
                    ["deploymentTargetId"] = TestData.DefaultDeploymentTargetId.ToUpperInvariant(),
                    ["storageClassName"] = "fast",
                });

        using var response = await Client.PutAsJsonAsync(Profile, body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>The part of a placement that the reference checks read.</summary>
    private static BsonDocument Placement(string deploymentTargetId) => new()
    {
        ["ResolvedPlacement"] = new BsonDocument
        {
            ["DeploymentTargetId"] = ObjectId.Parse(deploymentTargetId),
            ["Storage"] = new BsonDocument
            {
                ["StorageProfileId"] = ObjectId.Parse(TestData.DefaultStorageProfileId),
            },
        },
    };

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
