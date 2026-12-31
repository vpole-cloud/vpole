// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.StorageProfiles.Application.Endpoints;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.StorageProfiles;

/// <summary>What a platform administrator learns about the use of a profile, without access to any tenant.</summary>
[Collection(IntegrationTestCollection.Global3)]
public sealed class StorageProfileUsageApiTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture)
{
    private const string OtherProfileId = "507f1f77bcf86cd7994390a2";
    private const string FirstTenant = "507f1f77bcf86cd7994390b1";
    private const string SecondTenant = "507f1f77bcf86cd7994390b2";

    [Fact]
    public async Task Usage_counts_resources_and_tenants_and_names_none_of_them()
    {
        await Fixture.Database
            .GetCollection<BsonDocument>("ResourceDeployments")
            .InsertManyAsync(
                [
                    Placement(FirstTenant, "pole/postgresql", TestData.DefaultStorageProfileId),
                    Placement(FirstTenant, "pole/redis", TestData.DefaultStorageProfileId),
                    Placement(
                        SecondTenant,
                        "pole/postgresql",
                        TestData.DefaultStorageProfileId,
                        ResourceDeploymentOperation.Delete),
                    Placement(SecondTenant, "pole/redis", OtherProfileId),
                    // It uses no storage, so no storage profile counts it.
                    Placement(SecondTenant, "pole/web-service", storageProfileId: null),
                ],
                new InsertManyOptions { BypassDocumentValidation = true });

        using var response = await GetAsync(TestData.DefaultStorageProfileId, platformAdministrator: true);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(
            ["deletedResources", "resources", "tenants"],
            body.EnumerateObject().Select(property => property.Name).Order());
        Assert.Equal(
            new StorageProfileUsageDto(Resources: 3, Tenants: 2, DeletedResources: 1),
            body.Deserialize<StorageProfileUsageDto>(JsonSerializerOptions.Web));
    }

    [Fact]
    public async Task Unused_profile_has_no_usage_and_an_unknown_one_is_not_found()
    {
        using var unused = await GetAsync(TestData.DefaultStorageProfileId, platformAdministrator: true);
        Assert.Equal(
            new StorageProfileUsageDto(0, 0, 0),
            await unused.Content.ReadFromJsonAsync<StorageProfileUsageDto>());

        using var unknown = await GetAsync(OtherProfileId, platformAdministrator: true);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task Usage_needs_the_platform_role()
    {
        using var response = await GetAsync(TestData.DefaultStorageProfileId, platformAdministrator: false);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private async Task<HttpResponseMessage> GetAsync(string profileId, bool platformAdministrator)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/v1/platform/storage/profiles/{profileId}/usage");
        if (platformAdministrator)
            request.Headers.Add("X-Test-Platform-Admin", "true");
        return await Client.SendAsync(request);
    }

    private static BsonDocument Placement(
        string tenantId,
        string resourceType,
        string? storageProfileId,
        ResourceDeploymentOperation operation = ResourceDeploymentOperation.Apply)
    {
        var placement = new BsonDocument
        {
            ["Compute"] = new BsonDocument { ["ComputeProfileId"] = ObjectId.GenerateNewId() },
        };
        if (storageProfileId is not null)
            placement["Storage"] = new BsonDocument { ["StorageProfileId"] = ObjectId.Parse(storageProfileId) };
        return new BsonDocument
        {
            ["TenantId"] = ObjectId.Parse(tenantId),
            ["ResourceType"] = resourceType,
            ["ResourceId"] = ObjectId.GenerateNewId(),
            ["RuntimeCellId"] = ObjectId.GenerateNewId(),
            ["PlacementKey"] = ObjectId.GenerateNewId().ToString(),
            ["DesiredOperation"] = (int)operation,
            ["ResolvedPlacement"] = placement,
        };
    }
}
