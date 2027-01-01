// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.ComputeProfiles.Application.Endpoints;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Domain;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Pole.Workloads;
using Xunit;

namespace Pole.Tests.Integration.ComputeProfiles;

/// <summary>What a platform administrator learns about the use of a profile, without access to any tenant.</summary>
[Collection(IntegrationTestCollection.Global3)]
public sealed class ComputeProfileUsageApiTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture)
{
    private const string ProfileId = "507f1f77bcf86cd7994390a1";
    private const string OtherProfileId = "507f1f77bcf86cd7994390a2";
    private const string FirstTenant = "507f1f77bcf86cd7994390b1";
    private const string SecondTenant = "507f1f77bcf86cd7994390b2";

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await Fixture.Database
            .GetCollection<ComputeProfile>("ComputeProfiles")
            .InsertOneAsync(ComputeProfileTestData.CreateProfile(TestData.DefaultDeploymentTargetId, id: ProfileId));
    }

    [Fact]
    public async Task Usage_counts_resources_and_tenants_and_names_none_of_them()
    {
        var spread = ObjectId.GenerateNewId().ToString();
        await PlaceAsync(
            Placement(FirstTenant, "pole/web-service", spread),
            // The same resource on another target is still one resource.
            Placement(FirstTenant, "pole/web-service", spread),
            Placement(FirstTenant, "pole/postgresql", ObjectId.GenerateNewId().ToString()),
            Placement(SecondTenant, "pole/redis", ObjectId.GenerateNewId().ToString()),
            Placement(
                SecondTenant,
                "pole/web-service",
                ObjectId.GenerateNewId().ToString(),
                ResourceDeploymentOperation.Delete),
            Placement(
                SecondTenant,
                "pole/web-service",
                ObjectId.GenerateNewId().ToString(),
                profileId: OtherProfileId));

        using var response = await GetAsync(ProfileId, platformAdministrator: true);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(
            ["deletedResources", "resources", "tenants"],
            body.EnumerateObject().Select(property => property.Name).Order());
        Assert.Equal(
            new ComputeProfileUsageDto(Resources: 4, Tenants: 2, DeletedResources: 1),
            body.Deserialize<ComputeProfileUsageDto>(JsonSerializerOptions.Web));
    }

    /// <summary>The placement of a kept resource looks like any other, so its registration says that it is deleted.</summary>
    [Fact]
    public async Task Usage_counts_a_kept_resource_of_any_tenant_once()
    {
        string[] ids = [.. Enumerable.Range(0, 4).Select(_ => ObjectId.GenerateNewId().ToString())];
        await PlaceAsync(
            Placement(FirstTenant, "pole/postgresql", ids[0]),
            Placement(FirstTenant, "pole/redis", ids[1]),
            Placement(SecondTenant, "pole/postgresql", ids[2]),
            Placement(SecondTenant, "pole/postgresql", ids[2]),
            Placement(SecondTenant, "pole/redis", ids[3]));
        await Fixture.DbContext.ResourceRegistrations.InsertManyAsync(
        [
            Registration(FirstTenant, "pole/postgresql", ids[0], DateTime.UtcNow.AddDays(1)),
            Registration(FirstTenant, "pole/redis", ids[1]),
            // Its time is over, and its data is not erased yet.
            Registration(SecondTenant, "pole/postgresql", ids[2], DateTime.UtcNow.AddDays(-1)),
            Registration(SecondTenant, "pole/redis", ids[3]),
        ]);

        using var response = await GetAsync(ProfileId, platformAdministrator: true);

        Assert.Equal(
            new ComputeProfileUsageDto(Resources: 4, Tenants: 2, DeletedResources: 2),
            await response.Content.ReadFromJsonAsync<ComputeProfileUsageDto>());
    }

    [Fact]
    public async Task Unused_profile_has_no_usage_and_an_unknown_one_is_not_found()
    {
        using var unused = await GetAsync(ProfileId, platformAdministrator: true);
        Assert.Equal(
            new ComputeProfileUsageDto(0, 0, 0),
            await unused.Content.ReadFromJsonAsync<ComputeProfileUsageDto>());

        using var unknown = await GetAsync(OtherProfileId, platformAdministrator: true);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task Usage_needs_the_platform_role()
    {
        using var response = await GetAsync(ProfileId, platformAdministrator: false);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private async Task<HttpResponseMessage> GetAsync(string profileId, bool platformAdministrator)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/v1/platform/compute-profiles/{profileId}/usage");
        if (platformAdministrator)
            request.Headers.Add("X-Test-Platform-Admin", "true");
        return await Client.SendAsync(request);
    }

    private Task PlaceAsync(params BsonDocument[] placements) => Fixture.Database
        .GetCollection<BsonDocument>("ResourceDeployments")
        .InsertManyAsync(placements, new InsertManyOptions { BypassDocumentValidation = true });

    private static ResourceRegistration Registration(
        string tenantId,
        string resourceType,
        string resourceId,
        DateTime? keptUntilUtc = null) => ResourceRegistrationFactory.Create(
            tenantId,
            ObjectId.GenerateNewId().ToString(),
            ResourceTypeId.Create(resourceType),
            resourceId,
            resourceId,
            owningPluginId: null,
            new ResourceRegistrationFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow)) with
        {
            KeptUntilUtc = keptUntilUtc,
        };

    private static BsonDocument Placement(
        string tenantId,
        string resourceType,
        string resourceId,
        ResourceDeploymentOperation operation = ResourceDeploymentOperation.Apply,
        string profileId = ProfileId) => new()
    {
        ["TenantId"] = ObjectId.Parse(tenantId),
        ["ResourceType"] = resourceType,
        ["ResourceId"] = ObjectId.Parse(resourceId),
        ["RuntimeCellId"] = ObjectId.GenerateNewId(),
        ["PlacementKey"] = ObjectId.GenerateNewId().ToString(),
        ["DesiredOperation"] = (int)operation,
        ["ResolvedPlacement"] = new BsonDocument
        {
            ["Compute"] = new BsonDocument { ["ComputeProfileId"] = ObjectId.Parse(profileId) },
        },
    };
}
