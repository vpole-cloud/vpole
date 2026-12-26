// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceGroups.Application;
using Pole.Features.ResourceGroups.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

/// <summary>
///     The read scope applied to resource groups themselves: a group is its own group, so the list shows only the
///     visible groups and every route under a hidden group, including its isolation scopes, runtime cells and
///     registered resources, is <c>resource-groups.not-found</c>. Creating a group needs the write permission in every
///     group of the tenant.
/// </summary>
[Collection(IntegrationTestCollection.Tenant3)]
public sealed class ResourceGroupsReadScopeTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private const string Route = "/api/v1/resource-groups";
    private const string NotFound = "resource-groups.not-found";
    private const string PermissionRequired = "tenant.authorization.permission-required";

    private readonly TestResourceGroupAccess groupAccess = new();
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
    }

    [Fact]
    public async Task The_list_pages_and_counts_only_visible_groups()
    {
        groupAccess.Select(Data.TenantId, visibleA.Id, visibleC.Id);

        var first = await PageAsync(1);
        var second = await PageAsync(2);

        Assert.Equal(2, first.TotalCount);
        Assert.Equal(2, second.TotalCount);
        Assert.Equal(new[] { visibleA.Id, visibleC.Id }.Order(), first.Ids.Concat(second.Ids).Order());
    }

    [Fact]
    public async Task An_empty_selection_forbids_the_list()
    {
        groupAccess.Select(Data.TenantId);

        using var response = await Client.GetAsync($"{Route}?pageNumber=1&pageSize=1");
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{response.StatusCode} {body}");
        Assert.Contains(PermissionRequired, body);
    }

    [Fact]
    public async Task Every_route_under_a_hidden_group_is_not_found_and_changes_nothing()
    {
        groupAccess.Select(Data.TenantId, visibleA.Id);
        var before = await StoredStateAsync(hidden.Id);

        foreach (var route in ReadRoutes(hidden.Id))
            Assert.Contains(NotFound, await SendAsync(HttpMethod.Get, route, null, HttpStatusCode.NotFound));
        foreach (var (method, route, body, _) in Writes(hidden.Id))
            Assert.Contains(NotFound, await SendAsync(method, route, body, HttpStatusCode.NotFound));

        Assert.Equal(before, await StoredStateAsync(hidden.Id));
    }

    [Fact]
    public async Task A_visible_group_is_readable_but_forbids_writes_its_role_lacks()
    {
        groupAccess.Grant(Data.TenantId, new Dictionary<string, TenantRole> { [visibleA.Id] = TenantRole.Viewer });
        var before = await StoredStateAsync(visibleA.Id);

        foreach (var route in ReadRoutes(visibleA.Id).Take(4))
            await SendAsync(HttpMethod.Get, route, null, HttpStatusCode.OK);
        foreach (var (method, route, body, permission) in Writes(visibleA.Id))
            Assert.Contains(permission, await SendAsync(method, route, body, HttpStatusCode.Forbidden));

        Assert.Equal(before, await StoredStateAsync(visibleA.Id));
    }

    /// <summary>A new group is outside every existing group, so its creation needs the write permission in all of them.</summary>
    [Fact]
    public async Task Creating_a_group_requires_the_write_permission_in_every_group()
    {
        var body = new { name = "created-group", description = "", tags = Array.Empty<string>() };
        groupAccess.Grant(
            Data.TenantId,
            new Dictionary<string, TenantRole>
            {
                [visibleA.Id] = TenantRole.Owner,
                [hidden.Id] = TenantRole.Owner,
                [visibleC.Id] = TenantRole.Owner,
            });
        var groups
            = await Fixture.DbContext.ResourceGroups.CountDocumentsAsync(group => group.TenantId == Data.TenantId);

        var refused = await SendAsync(HttpMethod.Post, Route, body, HttpStatusCode.Forbidden);

        Assert.Contains(PermissionRequired, refused);
        Assert.Contains(ResourceGroupsPermissions.Write, refused);
        Assert.Equal(
            groups,
            await Fixture.DbContext.ResourceGroups.CountDocumentsAsync(group => group.TenantId == Data.TenantId));

        groupAccess.Reset(Data.TenantId);
        await SendAsync(HttpMethod.Post, Route, body, HttpStatusCode.Created);
    }

    /// <summary>Deleting a group ends other members' roles, so no role in the group grants it.</summary>
    [Fact]
    public async Task Deleting_a_group_requires_a_tenant_wide_role()
    {
        groupAccess.GrantGroupOnly(
            Data.TenantId,
            new Dictionary<string, TenantRole> { [visibleA.Id] = TenantRole.Admin });
        var before = await StoredStateAsync(visibleA.Id);

        var refused = await SendAsync(HttpMethod.Delete, $"{Route}/{visibleA.Id}", null, HttpStatusCode.Forbidden);

        Assert.Contains(PermissionRequired, refused);
        Assert.Contains(ResourceGroupsPermissions.Delete, refused);
        Assert.Equal(before, await StoredStateAsync(visibleA.Id));
    }

    private static IEnumerable<string> ReadRoutes(string groupId) =>
    [
        $"{Route}/{groupId}",
        $"{Route}/{groupId}/isolation-scopes",
        $"{Route}/{groupId}/runtime-cells",
        $"{Route}/{groupId}/resources",
        $"{Route}/{groupId}/isolation-scopes/{ObjectId.GenerateNewId()}",
        $"{Route}/{groupId}/runtime-cells/{ObjectId.GenerateNewId()}",
    ];

    private static IEnumerable<(HttpMethod Method, string Route, object? Body, string Permission)> Writes(
        string groupId) =>
    [
        (HttpMethod.Put, $"{Route}/{groupId}", new { description = "changed", tags = new[] { "changed" } },
            ResourceGroupsPermissions.Write),
        (HttpMethod.Post, $"{Route}/{groupId}/isolation-scopes", new { name = "added" },
            ResourceGroupsPermissions.Write),
        (HttpMethod.Delete, $"{Route}/{groupId}/isolation-scopes/{ObjectId.GenerateNewId()}", null,
            ResourceGroupsPermissions.DeleteIsolationScope),
        (HttpMethod.Post, $"{Route}/{groupId}/runtime-cells/{ObjectId.GenerateNewId()}/retry", null,
            ResourceGroupsPermissions.Write),
    ];

    private async Task<string> StoredStateAsync(string groupId)
    {
        var group = await Fixture.DbContext.ResourceGroups.Find(item => item.Id == groupId).SingleAsync();
        var scopes = await Fixture.DbContext.IsolationScopes.CountDocumentsAsync(scope =>
            scope.ResourceGroupId == groupId);
        return $"revision={group.Revision};lifecycle={group.Lifecycle.GetType().Name};" +
            $"description={group.Description};scopes={scopes}";
    }

    private async Task<(IReadOnlyList<string> Ids, long TotalCount)> PageAsync(int pageNumber)
    {
        var route = $"{Route}?pageNumber={pageNumber}&pageSize=1";
        var body = await SendAsync(HttpMethod.Get, route, null, HttpStatusCode.OK);
        using var document = JsonDocument.Parse(body);
        var ids = document.RootElement
            .GetProperty("items")
            .EnumerateArray()
            .Select(item => item.GetProperty("id").GetString()!)
            .ToArray();
        return (ids, document.RootElement.GetProperty("totalCount").GetInt64());
    }

    private async Task<string> SendAsync(
        HttpMethod method,
        string route,
        object? body,
        HttpStatusCode expected)
    {
        using var request = new HttpRequestMessage(method, route);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        using var response = await Client.SendAsync(request);
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{method} {route}: {response.StatusCode} {content}");
        return content;
    }
}
