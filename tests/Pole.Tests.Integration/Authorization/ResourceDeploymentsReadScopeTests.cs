// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceDeployments.Application;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Domain;
using Pole.Tests.Integration.Infrastructure;
using Pole.Workloads;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

/// <summary>
///     The read scope applied to resource deployments, which belong to their resource's group: the operations view
///     derives items, totals and state counts from one scoped filter, a resource's deployment set shows only visible
///     deployments, and every route under a hidden deployment is <c>resource-deployments.not-found</c>.
/// </summary>
[Collection(IntegrationTestCollection.Tenant4)]
public sealed class ResourceDeploymentsReadScopeTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private const string Route = "/api/v1/resource-deployments";
    private const string NotFound = "resource-deployments.not-found";
    private const string PermissionRequired = "tenant.authorization.permission-required";
    private const int PerGroup = 3;
    private const string RetryQuery = "expectedRevision=1&expectedOperation=Apply";
    private static readonly ResourceTypeId ResourceType = ResourceTypeId.Create("pole/web-service");

    private readonly TestResourceGroupAccess groupAccess = new();
    private readonly Dictionary<string, string> groupOf = new(StringComparer.Ordinal);
    private ResourceGroup visibleA = null!;
    private ResourceGroup hidden = null!;
    private ResourceGroup visibleC = null!;

    protected override void ConfigureTestServices(IServiceCollection services) => groupAccess.ReplaceIn(services);

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        visibleA = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("visible-a"));
        hidden = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("hidden-b"));
        visibleC = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("visible-c"));
        foreach (var group in new[] { visibleA, hidden, visibleC })
            for (var index = 0; index < PerGroup; index++)
                groupOf[(await SeedAsync(Data.TenantId, group.Id)).Id] = group.Id;
        await SeedAsync(ObjectId.GenerateNewId().ToString(), visibleA.Id);
    }

    [Fact]
    public async Task Operations_items_totals_and_state_counts_share_the_scope()
    {
        groupAccess.Select(Data.TenantId, visibleA.Id, visibleC.Id);

        var all = await ReadAllOperationsAsync(null, 2 * PerGroup);
        var narrowed = await ReadAllOperationsAsync(visibleC.Id, PerGroup);
        var hiddenPage = await OperationsPageAsync(1, hidden.Id);

        Assert.Equal(IdsIn(visibleA.Id, visibleC.Id).Order(), all.Order());
        Assert.Equal(IdsIn(visibleC.Id).Order(), narrowed.Order());
        Assert.Empty(hiddenPage.Ids);
        Assert.Equal(0, hiddenPage.TotalCount);
        Assert.Equal(0, hiddenPage.CountsTotal);
    }

    [Fact]
    public async Task An_empty_selection_forbids_the_operations_view()
    {
        groupAccess.Select(Data.TenantId);

        using var response = await Client.GetAsync($"{Route}/operations?pageNumber=1&pageSize=2");
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{response.StatusCode} {body}");
        Assert.Contains(PermissionRequired, body);
    }

    [Fact]
    public async Task A_resources_deployment_set_shows_only_visible_deployments()
    {
        groupAccess.Select(Data.TenantId, visibleA.Id);
        var visible = await Fixture.DbContext
            .ResourceDeployments
            .Find(d => d.Id == IdsIn(visibleA.Id)[0])
            .SingleAsync();
        var invisible
            = await Fixture.DbContext.ResourceDeployments.Find(d => d.Id == IdsIn(hidden.Id)[0]).SingleAsync();

        Assert.Single(await SetAsync(visible.ResourceId));
        Assert.Empty(await SetAsync(invisible.ResourceId));
    }

    [Fact]
    public async Task Every_route_under_a_hidden_deployment_is_not_found_and_changes_nothing()
    {
        groupAccess.Select(Data.TenantId, visibleA.Id);

        foreach (var id in IdsIn(hidden.Id, visibleC.Id))
        {
            var before = await StoredStateAsync(id);
            foreach (var (method, route) in Routes(id))
                Assert.Contains(NotFound, await SendAsync(method, route, HttpStatusCode.NotFound));
            Assert.Equal(before, await StoredStateAsync(id));
        }
    }

    [Fact]
    public async Task A_visible_deployment_forbids_a_retry_its_group_role_lacks()
    {
        groupAccess.Grant(Data.TenantId, new Dictionary<string, TenantRole> { [visibleA.Id] = TenantRole.Viewer });
        var id = IdsIn(visibleA.Id)[0];
        var before = await StoredStateAsync(id);

        var refused = await SendAsync(HttpMethod.Post, $"{Route}/{id}/retry?{RetryQuery}", HttpStatusCode.Forbidden);

        Assert.Contains(ResourceDeploymentsPermissions.Write, refused);
        Assert.Equal(before, await StoredStateAsync(id));

        groupAccess.Grant(Data.TenantId, new Dictionary<string, TenantRole> { [visibleA.Id] = TenantRole.Member });
        using var authorized = await Client.PostAsync($"{Route}/{id}/retry?{RetryQuery}", null);
        Assert.True(
            authorized.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.NotFound),
            await authorized.Content.ReadAsStringAsync());
    }

    /// <summary>Handlers accept any hex case, so the group check must find an upper-case ID too.</summary>
    [Fact]
    public async Task An_upper_case_deployment_id_reaches_the_same_group_check()
    {
        var id = IdsIn(visibleA.Id)[0];
        var upper = id.ToUpperInvariant();
        Assert.NotEqual(id, upper);

        groupAccess.Grant(Data.TenantId, new Dictionary<string, TenantRole> { [visibleA.Id] = TenantRole.Viewer });
        var refused = await SendAsync(HttpMethod.Post, $"{Route}/{upper}/retry?{RetryQuery}", HttpStatusCode.Forbidden);
        Assert.Contains(ResourceDeploymentsPermissions.Write, refused);

        // The diagnostics handler loads the canonical ID, so a visible deployment answers under any hex case.
        using (var read = await Client.GetAsync($"{Route}/{upper}/diagnostics"))
            Assert.True(
                read.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.NotFound),
                $"{read.StatusCode} {await read.Content.ReadAsStringAsync()}");

        groupAccess.Select(Data.TenantId, visibleC.Id);
        Assert.Contains(
            NotFound,
            await SendAsync(HttpMethod.Get, $"{Route}/{upper}/diagnostics", HttpStatusCode.NotFound));
    }

    private static IEnumerable<(HttpMethod Method, string Route)> Routes(string id) =>
    [
        (HttpMethod.Get, $"{Route}/{id}/diagnostics"),
        (HttpMethod.Get, $"{Route}/{id}/observation"),
        (HttpMethod.Get, $"{Route}/{id}/runtime-logs?instanceUid=pod-1&container=app&expectedRevision=1&tailLines=10"),
        (HttpMethod.Post, $"{Route}/{id}/retry?{RetryQuery}"),
    ];

    private IReadOnlyList<string> IdsIn(params string[] groups) =>
        groupOf.Where(pair => groups.Contains(pair.Value)).Select(pair => pair.Key).ToArray();

    private Task<ResourceDeployment> SeedAsync(string tenantId, string resourceGroupId) =>
        Fixture.DbContext.InsertResourceDeploymentAsync(
            tenantId,
            ResourceType,
            ObjectId.GenerateNewId().ToString(),
            resourceGroupId);

    private async Task<string> StoredStateAsync(string id)
    {
        var deployment = await Fixture.DbContext.ResourceDeployments.Find(d => d.Id == id).SingleAsync();
        return $"revision={deployment.Revision};generation={deployment.DesiredGeneration};" +
            $"state={deployment.State.GetType().Name}";
    }

    private async Task<IReadOnlyList<string>> ReadAllOperationsAsync(string? resourceGroupId, int expectedTotal)
    {
        var seen = new List<string>();
        for (var pageNumber = 1; pageNumber <= (expectedTotal + 1) / 2 + 1; pageNumber++)
        {
            var page = await OperationsPageAsync(pageNumber, resourceGroupId);
            Assert.Equal(expectedTotal, page.TotalCount);
            Assert.Equal(expectedTotal, page.CountsTotal);
            seen.AddRange(page.Ids);
        }

        Assert.Equal(expectedTotal, seen.Count);
        Assert.Equal(seen.Count, seen.Distinct().Count());
        return seen;
    }

    private async Task<(IReadOnlyList<string> Ids, long TotalCount, long CountsTotal)> OperationsPageAsync(
        int pageNumber,
        string? resourceGroupId)
    {
        var route = $"{Route}/operations?pageNumber={pageNumber}&pageSize=2" +
            (resourceGroupId is null ? "" : $"&resourceGroupId={resourceGroupId}");
        var body = await SendAsync(HttpMethod.Get, route, HttpStatusCode.OK);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var ids = root.GetProperty("items")
            .EnumerateArray()
            .Select(item => item.GetProperty("deployment").GetProperty("id").GetString()!)
            .ToArray();
        var counts = root.GetProperty("counts").EnumerateObject().Sum(count => count.Value.GetInt64());
        return (ids, root.GetProperty("totalCount").GetInt64(), counts);
    }

    private async Task<JsonElement[]> SetAsync(string resourceId)
    {
        var body = await SendAsync(
            HttpMethod.Get,
            $"{Route}?resourceType={ResourceType.Value}&resourceId={resourceId}",
            HttpStatusCode.OK);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.EnumerateArray().Select(item => item.Clone()).ToArray();
    }

    private async Task<string> SendAsync(
        HttpMethod method,
        string route,
        HttpStatusCode expected)
    {
        using var request = new HttpRequestMessage(method, route);
        using var response = await Client.SendAsync(request);
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{method} {route}: {response.StatusCode} {content}");
        return content;
    }
}
