// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.PrivateAccess.Application;
using Pole.Features.PrivateAccess.Application.Endpoints;
using Pole.Features.PrivateAccess.Domain;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Tenants.Domain;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceDeployments;
using Pole.Workloads;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

/// <summary>
///     Private Access grants are independent of resource-group roles: a tenant administrator issued each one, so its
///     subject uses it without a role in the resource's group, and it opens nothing else there. Managing grants stays
///     a tenant-wide Admin permission that no group role grants.
/// </summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed class PrivateAccessReadScopeContractTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private const string Route = "/api/v1/private-access/grants";
    private const string GrantMissing = "private-access.grant-missing";

    private readonly TestResourceGroupAccess groupAccess = new();
    private ResourceGroup visible = null!;
    private ResourceGroup hidden = null!;
    private PrivateAccessGrant visibleGrant = null!;
    private PrivateAccessGrant hiddenGrant = null!;

    protected override void ConfigureTestServices(IServiceCollection services) => groupAccess.ReplaceIn(services);

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        visible = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("visible"));
        hidden = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("hidden"));
        visibleGrant = Grant(visible.Id, ObjectId.GenerateNewId().ToString());
        hiddenGrant = Grant(hidden.Id, ObjectId.GenerateNewId().ToString());
        await Grants().InsertManyAsync([visibleGrant, hiddenGrant]);
    }

    [Fact]
    public async Task Own_grants_are_listed_and_read_without_a_role_in_the_resource_group()
    {
        groupAccess.GrantGroupOnly(
            Data.TenantId,
            new Dictionary<string, TenantRole> { [visible.Id] = TenantRole.Viewer });

        var listed = await Client.GetFromJsonAsync<PrivateAccessGrantDto[]>(Route);
        Assert.Equal(
            new[] { visibleGrant.Id, hiddenGrant.Id }.Order(),
            listed!.Select(grant => grant.Id).Order());
        using (var read = await Client.GetAsync($"{Route}/{hiddenGrant.Id}"))
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);

        // The grant opens neither its resource nor the group.
        using (var resource = await Client.GetAsync($"/api/v1/redis/{hiddenGrant.ResourceId}"))
            Assert.Equal(HttpStatusCode.NotFound, resource.StatusCode);
        using (var group = await Client.GetAsync($"/api/v1/resource-groups/{hidden.Id}"))
            Assert.Equal(HttpStatusCode.NotFound, group.StatusCode);
    }

    [Fact]
    public async Task A_missing_grant_and_another_members_grant_receive_the_same_answer()
    {
        // Stored, because the handler re-checks the live membership instead of the request's context.
        var caller = TenantFactory.CreateMember(Data.TenantId, Data.UserId, Data.UserEmail, TenantRole.Viewer) with
        {
            Role = null,
            ResourceGroupRoles = [new TenantMemberGroupRole(visible.Id, TenantRole.Admin)],
        };
        await Fixture.DbContext.Tenants.UpdateOneAsync(
            tenant => tenant.Id == Data.TenantId,
            Builders<Tenant>.Update.Set(tenant => tenant.Members, [caller]));
        var foreign = Grant(visible.Id, ObjectId.GenerateNewId().ToString()) with { SubjectUserId = "someone-else" };
        await Grants().InsertOneAsync(foreign);

        foreach (var id in new[] { foreign.Id, ObjectId.GenerateNewId().ToString() })
        {
            await AssertNotFoundAsync(await Client.GetAsync($"{Route}/{id}"), GrantMissing);
            await AssertNotFoundAsync(
                await Client.PostAsync($"{Route}/{id}/sessions", null),
                "private-access.grant-unavailable");
        }

        Assert.DoesNotContain(
            await Client.GetFromJsonAsync<PrivateAccessGrantDto[]>(Route) ?? [],
            grant => grant.Id == foreign.Id);
    }

    [Fact]
    public async Task A_session_for_a_grant_in_a_hidden_group_reaches_the_grant_checks()
    {
        groupAccess.GrantGroupOnly(
            Data.TenantId,
            new Dictionary<string, TenantRole> { [visible.Id] = TenantRole.Viewer });

        // This test never created the deployment, so admission stops there and not at the group.
        using var response = await Client.PostAsync($"{Route}/{hiddenGrant.Id}/sessions", null);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("private-access.deployment-unavailable", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Resource_grant_options_need_no_role_in_the_resource_group()
    {
        var redis = await Fixture.Database.InsertRedisAsync(
            Data.TenantId,
            hidden.Id,
            "orders",
            TestData.DefaultStorageProfileId);
        var deploymentId = ObjectId.GenerateNewId().ToString();
        await Fixture.DbContext.ResourceDeployments.InsertOneAsync(AppliedDeployment(redis.Id, deploymentId));
        var grant = Grant(hidden.Id, redis.Id) with { ResourceDeploymentId = deploymentId };
        await Grants().InsertOneAsync(grant);
        await Fixture.DbContext.ResourceRegistrations.InsertOneAsync(
            ResourceRegistrationFactory.Create(
                Data.TenantId,
                hidden.Id,
                ResourceTypeId.Create("pole/redis"),
                redis.Id,
                "orders",
                owningPluginId: null,
                new ResourceRegistrationFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow)));

        groupAccess.Select(Data.TenantId, visible.Id);
        Assert.Equal(grant.Id, Assert.Single((await OptionsAsync()).Items).GrantId);
        var listed = Assert.Single(
            (await Client.GetFromJsonAsync<OwnPrivateAccessGrantDto[]>(Route))!,
            item => item.Id == grant.Id);
        Assert.Equal(("orders", true), (listed.ResourceName, listed.Available));
    }

    [Fact]
    public async Task A_group_role_never_manages_grants()
    {
        groupAccess.GrantGroupOnly(
            Data.TenantId,
            new Dictionary<string, TenantRole> { [visible.Id] = TenantRole.Owner, [hidden.Id] = TenantRole.Owner });

        foreach (var (method, route, body) in new (HttpMethod, string, object?)[]
                 {
                     (HttpMethod.Get, $"{Route}/manage", null),
                     (HttpMethod.Delete, $"{Route}/{visibleGrant.Id}", null),
                     (HttpMethod.Post, Route, new
                     {
                         subjectUserId = Data.UserId,
                         resourceType = "pole/redis",
                         resourceId = ObjectId.GenerateNewId().ToString(),
                         resourceDeploymentId = ObjectId.GenerateNewId().ToString(),
                         endpointId = "redis",
                         expiresAtUtc = DateTime.UtcNow.AddHours(1),
                     }),
                 })
        {
            using var request = new HttpRequestMessage(method, route);
            if (body is not null)
                request.Content = JsonContent.Create(body);
            using var response = await Client.SendAsync(request);
            var content = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{method} {route}: {content}");
            Assert.Contains(PrivateAccessPermissions.GrantsManage, content);
        }

        Assert.IsType<ActivePrivateAccessGrant>(
            (await Grants().Find(grant => grant.Id == visibleGrant.Id).SingleAsync()).State);

        // The tenant-wide role manages every group's grants.
        groupAccess.Reset(Data.TenantId);
        var managed = await Client.GetFromJsonAsync<PrivateAccessGrantDto[]>($"{Route}/manage");
        Assert.Equal(
            new[] { visibleGrant.Id, hiddenGrant.Id }.Order(),
            managed!.Select(grant => grant.Id).Order());
    }

    private static async Task AssertNotFoundAsync(HttpResponseMessage response, string code)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, body);
            Assert.Contains(code, body);
        }
    }

    private async Task<PrivateAccessResourceGrantOptions> OptionsAsync()
    {
        using var response = await Client.GetAsync("/api/v1/private-access/resources/redis/grants?name=orders");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<PrivateAccessResourceGrantOptions>())!;
    }

    private ResourceDeployment AppliedDeployment(string resourceId, string deploymentId)
    {
        var now = DateTime.UtcNow;
        var deployment = ResourceDeploymentFactory.Create(
            Data.TenantId,
            ResourceTypeId.Create("pole/redis"),
            resourceId,
            ObjectId.GenerateNewId().ToString(),
            ObjectId.GenerateNewId().ToString(),
            ResolvedResourcePlacement.Create(
                ObjectId.GenerateNewId().ToString(),
                TestData.DefaultDeploymentTargetId,
                "pole-private-access-scope",
                runtimeCellGeneration: 1,
                targetWorkloadConfigurationRevision: 1,
                ingress: null,
                storage: null,
                ResourceDeploymentTestData.Compute(),
                now),
            ResourcePlacementCapability.SingleTarget,
            runtimeCellReady: true,
            ResourceDeploymentFactory.DefaultOptions with
            {
                Id = deploymentId,
                CreatedAtUtc = now,
            });
        return deployment with { ObservedGeneration = 1, State = new AppliedResourceDeploymentState(1, now) };
    }

    private IMongoCollection<PrivateAccessGrant> Grants() =>
        Fixture.Database.GetCollection<PrivateAccessGrant>("PrivateAccessGrants");

    private PrivateAccessGrant Grant(string groupId, string resourceId) => PrivateAccessGrantFactory.Create(
        Data.TenantId,
        groupId,
        Data.UserId,
        "pole/redis",
        resourceId,
        ObjectId.GenerateNewId().ToString(),
        "redis",
        Data.UserId,
        DateTime.UtcNow,
        DateTime.UtcNow.AddHours(1));
}
