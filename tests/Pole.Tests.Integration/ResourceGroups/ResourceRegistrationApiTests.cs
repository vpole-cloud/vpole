// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Request;
using Pole.Features.ResourceGroups.Application.Common;
using Pole.Features.ResourceGroups.Contracts;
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

    /// <summary>The total counts only what matches, so the first page says whether more exist.</summary>
    [Theory]
    [InlineData("search=ORDERS", "orders-db", "orders-cache")]
    [InlineData("search=%20orders%20", "orders-db", "orders-cache")]
    [InlineData("search=.*", "literal.*")]
    [InlineData("resourceType=pole/redis", "orders-cache", "sessions")]
    [InlineData("search=orders&resourceType=pole/redis", "orders-cache")]
    [InlineData("search=nothing")]
    [InlineData("search=", "orders-db", "orders-cache", "sessions", "literal.*")]
    public async Task List_FiltersByNameAndType(string query, params string[] expected)
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var neighbour = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("neighbour"));
        await Fixture.DbContext.ResourceRegistrations.InsertManyAsync(
        [
            Register(group, "pole/postgresql", "orders-db"),
            Register(group, "pole/redis", "orders-cache"),
            Register(group, "pole/redis", "sessions"),
            Register(group, "pole/seaweedfs", "literal.*"),
            Register(neighbour, "pole/redis", "orders-elsewhere"),
        ]);

        using var response = await Client.GetAsync($"/api/v1/resource-groups/{group.Id}/resources?pageSize=1&{query}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var first = (await response.Content.ReadFromJsonAsync<PaginatedResponse<ResourceRegistrationDto>>())!;
        Assert.Equal(expected.Length, first.TotalCount);
        Assert.Equal(Math.Min(1, expected.Length), first.Items.Count());
        var all = (await Client.GetFromJsonAsync<PaginatedResponse<ResourceRegistrationDto>>(
            $"/api/v1/resource-groups/{group.Id}/resources?{query}"))!;
        Assert.Equal(expected.Order(), all.Items.Select(item => item.DisplayName).Order());
    }

    /// <summary>
    ///     The date is only shown, so writing it leaves both fences: an approved Git plan compares them. A registration
    ///     that was stored before the date existed has none.
    /// </summary>
    [Fact]
    public async Task List_says_until_when_a_deleted_resource_is_kept_and_no_fence_moves()
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var cache = Register(group, "pole/redis", "cache");
        await Fixture.DbContext.ResourceRegistrations.InsertOneAsync(cache);
        var stored = await Fixture.Database
            .GetCollection<BsonDocument>(Fixture.DbContext.ResourceRegistrations.CollectionNamespace.CollectionName)
            .Find(new BsonDocument("_id", ObjectId.Parse(cache.Id)))
            .SingleAsync();
        Assert.False(stored.Contains(nameof(ResourceRegistration.KeptUntilUtc)));
        Assert.Null(await ListedAsync());

        var until = new DateTime(2099, 1, 6, 10, 0, 0, DateTimeKind.Utc);
        await RecordAsync(until);
        Assert.Equal(until, await ListedAsync());
        await InTransactionAsync((services, session) => services.GetRequiredService<IResourceRegistrar>()
            .UpdateAsync(
                new UpdateRegisteredResourceRequest(
                    group.TenantId,
                    group.Id,
                    new ResourceRegistrationDescriptor(
                        ResourceTypeId.Create("pole/redis"),
                        cache.ResourceId,
                        "renamed")),
                session));
        Assert.Equal(until, await ListedAsync());

        var before = await FencesAsync();
        var events = await EventsAsync();
        await RecordAsync(null);
        Assert.Null(await ListedAsync());
        await RecordAsync(until);
        Assert.Equal(before, await FencesAsync());
        // Open pages of the group read it again after this event.
        Assert.Equal(events + 2, await EventsAsync());

        Task RecordAsync(DateTime? keptUntilUtc) => InTransactionAsync((services, session) =>
            services.GetRequiredService<RecordResourceRetention>()(
                new RecordResourceRetentionRequest(
                    group.TenantId,
                    ResourceTypeId.Create("pole/redis"),
                    cache.ResourceId,
                    keptUntilUtc),
                session));

        async Task<DateTime?> ListedAsync() => Assert.Single(
                (await Client.GetFromJsonAsync<PaginatedResponse<ResourceRegistrationDto>>(
                    $"/api/v1/resource-groups/{group.Id}/resources"))!.Items)
            .KeptUntilUtc;

        Task<long> EventsAsync() => Fixture.DbContext.CountOutboxMessagesAsync(
            group.TenantId,
            "pole.resource-groups/v1/resource-registration-updated");

        async Task<(long Group, long Registration)> FencesAsync() => (
            (await Fixture.DbContext.ResourceGroups.Find(item => item.Id == group.Id).SingleAsync()).RegistrationFence,
            (await Fixture.DbContext.ResourceRegistrations.Find(item => item.Id == cache.Id).SingleAsync())
            .ReferenceFence);
    }

    [Fact]
    public async Task List_RefusesAnInvalidFilter()
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());

        foreach (var query in new[] { "resourceType=not%20a%20type", $"search={new string('a', 201)}" })
        {
            using var response = await Client.GetAsync($"/api/v1/resource-groups/{group.Id}/resources?{query}");
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }

    private async Task InTransactionAsync(Func<IServiceProvider, IClientSessionHandle, Task> work)
    {
        await using var scope = ApiServices.CreateAsyncScope();
        using var session = await Fixture.Database.Client.StartSessionAsync();
        session.StartTransaction();
        await work(scope.ServiceProvider, session);
        await session.CommitTransactionAsync();
    }

    private static ResourceRegistration Register(
        ResourceGroup group,
        string type,
        string name) => ResourceRegistrationFactory.Create(
        group.TenantId,
        group.Id,
        ResourceTypeId.Create(type),
        ObjectId.GenerateNewId().ToString(),
        name,
        null,
        new ResourceRegistrationFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow));

    [Fact]
    public async Task List_ReturnsNotFound_ForAnotherTenantsGroup()
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(
            Data.SeedResourceGroup(tenantId: ObjectId.GenerateNewId().ToString()));

        using var response = await Client.GetAsync($"/api/v1/resource-groups/{group.Id}/resources");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
