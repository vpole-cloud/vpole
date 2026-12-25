// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using MongoDB.Bson;
using Pole.Features.Request;
using Pole.Features.ResourceGroups.Application.Common;
using Pole.Features.ResourceGroups.Domain;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.ResourceGroups;

[Collection(IntegrationTestCollection.Tenant3)]
public sealed class ResourceRegistrationApiTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    /// <summary>The kind names a resource in a request; a type that no manifest declares has none.</summary>
    [Theory]
    [InlineData("pole/web-service", "WebService")]
    [InlineData("pole/redis", "RedisService")]
    [InlineData("third-party/widget", null)]
    public async Task List_ReturnsTenantScopedRegistrationPage(string type, string? kind)
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        await Fixture.DbContext.ResourceRegistrations.InsertOneAsync(
            ResourceRegistrationFactory.Create(
                group.TenantId,
                group.Id,
                ResourceTypeId.Create(type),
                "widget-1",
                "Widget",
                kind is null ? "third-party" : null,
                new ResourceRegistrationFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow)));

        using var response = await Client.GetAsync(
            $"/api/v1/resource-groups/{group.Id}/resources?pageNumber=1&pageSize=10");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadFromJsonAsync<PaginatedResponse<ResourceRegistrationDto>>();
        Assert.NotNull(page);
        Assert.Equal(1, page.TotalCount);
        var registration = Assert.Single(page.Items);
        Assert.Equal(type, registration.ResourceTypeId);
        Assert.Equal(kind, registration.Kind);
        Assert.Equal("widget-1", registration.ResourceId);
    }

    [Fact]
    public async Task List_ReturnsNotFound_ForAnotherTenantsGroup()
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(
            Data.SeedResourceGroup(tenantId: ObjectId.GenerateNewId().ToString()));

        using var response = await Client.GetAsync($"/api/v1/resource-groups/{group.Id}/resources");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
