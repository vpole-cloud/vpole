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
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceDeployments;
using Pole.Workloads;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

/// <summary>
///     Private Access grants under the resource-group read scope. A grant stores its resource's group. A member's own
///     grants and sessions need the grant permission in that group, so a grant in a hidden group is the same 404 as a
///     missing one, and managing grants stays a tenant-wide Admin permission that no group role grants.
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
    public async Task Own_grants_are_listed_and_read_only_in_visible_groups()
    {
        groupAccess.Select(Data.TenantId, visible.Id);

        var listed = await Client.GetFromJsonAsync<PrivateAccessGrantDto[]>(Route);
        Assert.Equal(visibleGrant.Id, Assert.Single(listed!).Id);
        using (var read = await Client.GetAsync($"{Route}/{visibleGrant.Id}"))
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        await AssertMissingAsync(await Client.GetAsync($"{Route}/{hiddenGrant.Id}"));

        groupAccess.Reset(Data.TenantId);
        listed = await Client.GetFromJsonAsync<PrivateAccessGrantDto[]>(Route);
        Assert.Equal(2, listed!.Length);
    }

    [Fact]
    public async Task A_session_for_a_hidden_grant_is_missing_and_leaves_no_trace()
    {
        groupAccess.Grant(Data.TenantId, new Dictionary<string, TenantRole> { [visible.Id] = TenantRole.Viewer });

        await AssertMissingAsync(await Client.PostAsync($"{Route}/{hiddenGrant.Id}/sessions", null));

        var stored = await Grants().Find(grant => grant.Id == hiddenGrant.Id).SingleAsync();
        Assert.Equal(hiddenGrant.ReferenceFence, stored.ReferenceFence);
        Assert.Equal(
            0,
            await Fixture.Database.GetCollection<PrivateAccessSession>("PrivateAccessSessions")
                .CountDocumentsAsync(FilterDefinition<PrivateAccessSession>.Empty));
        Assert.Equal(
            0,
            await Fixture.Database.GetCollection<PrivateAccessAudit>("PrivateAccessAudit")
                .CountDocumentsAsync(FilterDefinition<PrivateAccessAudit>.Empty));

        // A visible grant reaches the handler, which checks the deployment this test never created.
        using var reached = await Client.PostAsync($"{Route}/{visibleGrant.Id}/sessions", null);
        var body = await reached.Content.ReadAsStringAsync();
        Assert.DoesNotContain(GrantMissing, body);
        Assert.DoesNotContain("permission-required", body);
    }

    [Fact]
    public async Task Resource_grant_options_are_empty_for_a_resource_in_a_hidden_group()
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

        groupAccess.Select(Data.TenantId, visible.Id);
        Assert.Empty((await OptionsAsync()).Items);

        groupAccess.Reset(Data.TenantId);
        Assert.Equal(grant.Id, Assert.Single((await OptionsAsync()).Items).GrantId);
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

    private async Task AssertMissingAsync(HttpResponseMessage response)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, body);
            Assert.Contains(GrantMissing, body);
            Assert.DoesNotContain(hidden.Id, body);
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
        return deployment with { State = new AppliedResourceDeploymentState(1, now) };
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
