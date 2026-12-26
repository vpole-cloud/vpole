// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.RedisServices.Application.Search;
using Pole.Features.ResourceGroups.Application.Search;
using Pole.Features.Search.Contracts;
using Pole.Features.WebServices.Application.Search;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Search;

/// <summary>
///     Search under the resource-group read scope, through HTTP and real Mongo. Every type is visible only in the
///     groups whose role grants that type's read permission; an ungrouped document needs every group.
/// </summary>
[Collection(IntegrationTestCollection.Tenant1)]
public sealed class SearchReadScopeTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private const int PageSize = 2;
    private const string Query = "orders";

    private readonly TestResourceGroupAccess groupAccess = new();
    private readonly Dictionary<string, string?> groupOf = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> typeOf = new(StringComparer.Ordinal);
    private string groupA = null!;
    private string hiddenB = null!;
    private string groupC = null!;
    private string hiddenWebService = null!;
    private string ungroupedWebService = null!;

    protected override void ConfigureTestServices(IServiceCollection services)
    {
        groupAccess.ReplaceIn(services);
        services.AddTestWidgetSearchSource();
    }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        groupA = ObjectId.GenerateNewId().ToString();
        hiddenB = ObjectId.GenerateNewId().ToString();
        groupC = ObjectId.GenerateNewId().ToString();

        // The same names in every group, without a group and in another tenant: only the scope tells them apart.
        foreach (var (group, name) in new[] { (groupA, "a"), (hiddenB, "b"), (groupC, "c") })
        {
            await ProjectAsync(
                Data.TenantId,
                ResourceGroupSearchProjection.SourceType,
                group,
                $"orders-group-{name}",
                group);
            for (var index = 0; index < 2; index++)
            {
                var id = NewId();
                await ProjectAsync(
                    Data.TenantId,
                    WebServiceSearchProjection.SourceType,
                    id,
                    $"orders-web-{index}-{name}",
                    group);
                if (group == hiddenB && index == 0)
                    hiddenWebService = id;
            }

            await ProjectAsync(
                Data.TenantId,
                RedisServiceSearchProjection.SourceType,
                NewId(),
                $"orders-cache-{name}",
                group);
            await ProjectAsync(
                Data.TenantId,
                TestWidgetSearchSource.SourceType,
                NewId(),
                $"orders-widget-{name}",
                group);
        }

        ungroupedWebService = NewId();
        await ProjectAsync(
            Data.TenantId,
            WebServiceSearchProjection.SourceType,
            ungroupedWebService,
            "orders-web-ungrouped",
            null);
        await ProjectAsync(Data.TenantId, TestWidgetSearchSource.SourceType, NewId(), "orders-widget-ungrouped", null);

        var otherTenant = ObjectId.GenerateNewId().ToString();
        await ProjectAsync(
            otherTenant,
            WebServiceSearchProjection.SourceType,
            NewId(),
            "orders-web-0-a",
            groupA,
            track: false);
        await ProjectAsync(
            otherTenant,
            WebServiceSearchProjection.SourceType,
            NewId(),
            "orders-web-x",
            null,
            track: false);
    }

    [Theory]
    [InlineData(1, 1, HttpStatusCode.OK)]
    [InlineData(1, 100, HttpStatusCode.OK)]
    [InlineData(1, 0, HttpStatusCode.BadRequest)]
    [InlineData(1, 101, HttpStatusCode.BadRequest)]
    [InlineData(0, 10, HttpStatusCode.BadRequest)]
    [InlineData(int.MaxValue, 100, HttpStatusCode.BadRequest)]
    public async Task Search_AcceptsOnlyBoundedPages(
        int pageNumber,
        int pageSize,
        HttpStatusCode expected)
    {
        using var response = await Client.GetAsync(
            $"/api/v1/search?query={Query}&pageNumber={pageNumber}&pageSize={pageSize}");

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task Items_and_totals_agree_on_every_page_for_the_visible_groups()
    {
        groupAccess.Select(Data.TenantId, groupA, groupC);

        var seen = await ReadAllPagesAsync(Query, null, Expected(groupA, groupC));

        Assert.DoesNotContain(seen, id => groupOf[id] == hiddenB);
    }

    [Fact]
    public async Task Every_group_covers_the_tenant_including_ungrouped_documents()
    {
        var seen = await ReadAllPagesAsync(Query, null, groupOf.Keys.ToArray());

        Assert.Contains(ungroupedWebService, seen);
    }

    [Fact]
    public async Task Selecting_every_group_still_hides_ungrouped_documents()
    {
        groupAccess.Select(Data.TenantId, groupA, hiddenB, groupC);

        var seen = await ReadAllPagesAsync(Query, null, Expected(groupA, hiddenB, groupC));

        Assert.DoesNotContain(ungroupedWebService, seen);
    }

    [Fact]
    public async Task Requested_types_are_combined_with_the_scope()
    {
        groupAccess.Select(Data.TenantId, groupA);

        await ReadAllPagesAsync(Query, ["RedisService"], Expected(groupA).Where(IsType("RedisService")).ToArray());
        await ReadAllPagesAsync(
            Query,
            ["WebService", "ResourceGroup"],
            Expected(groupA).Where(id => typeOf[id] is "WebService" or "ResourceGroup").ToArray());

        groupAccess.Reset(Data.TenantId);
        await ReadAllPagesAsync(Query, ["WebService"], groupOf.Keys.Where(IsType("WebService")).ToArray());
    }

    [Fact]
    public async Task An_exact_search_for_a_hidden_resource_finds_nothing()
    {
        groupAccess.Select(Data.TenantId, groupA, groupC);

        foreach (var query in new[] { "orders-web-0-b", "orders-group-b", hiddenWebService, "orders-web-ungrouped" })
        {
            var page = await SearchAsync(query, null, 1);
            Assert.Empty(page.Ids);
            Assert.Equal(0, page.TotalCount);
        }

        Assert.Equal([hiddenWebService], (await SearchWithoutScopeAsync(hiddenWebService)).Ids);
    }

    [Fact]
    public async Task A_visible_group_finds_its_own_document_but_not_a_hidden_group()
    {
        groupAccess.Select(Data.TenantId, groupA);

        var visible = await SearchAsync("orders-group", ["ResourceGroup"], 1);

        Assert.Equal([groupA], visible.Ids);
        Assert.Equal(1, visible.TotalCount);
    }

    [Fact]
    public async Task An_empty_selection_returns_no_results()
    {
        groupAccess.Select(Data.TenantId);

        var page = await SearchAsync(Query, null, 1);

        Assert.Empty(page.Ids);
        Assert.Equal(0, page.TotalCount);
    }

    /// <summary>
    ///     The widget read permission starts at Member, the built-in reads at Viewer: a Viewer in a group sees that
    ///     group's web services but not its widgets.
    /// </summary>
    [Fact]
    public async Task Each_type_is_scoped_by_its_own_read_permission()
    {
        groupAccess.Grant(
            Data.TenantId,
            new Dictionary<string, TenantRole> { [groupA] = TenantRole.Viewer, [groupC] = TenantRole.Member });

        await ReadAllPagesAsync(
            Query,
            null,
            Expected(groupA, groupC).Where(id => groupOf[id] == groupC || typeOf[id] != "Widget").ToArray());
    }

    [Fact]
    public async Task Access_changes_apply_to_the_next_search_without_reindexing()
    {
        groupAccess.Select(Data.TenantId, groupA);
        Assert.Empty((await SearchAsync("orders-web-0-b", null, 1)).Ids);

        groupAccess.Select(Data.TenantId, groupA, hiddenB);
        Assert.Equal([hiddenWebService], (await SearchAsync("orders-web-0-b", null, 1)).Ids);

        groupAccess.Grant(Data.TenantId, new Dictionary<string, TenantRole> { [hiddenB] = TenantRole.Viewer });
        Assert.Empty((await SearchAsync("orders-widget-b", null, 1)).Ids);

        groupAccess.Grant(Data.TenantId, new Dictionary<string, TenantRole> { [hiddenB] = TenantRole.Member });
        Assert.Single((await SearchAsync("orders-widget-b", null, 1)).Ids);

        // Every group with a tenant role that grants the built-in reads but not the widget read.
        groupAccess.Reset(Data.TenantId);
        await SetTenantRoleAsync(TenantRole.Viewer);
        await ReadAllPagesAsync(Query, null, groupOf.Keys.Where(id => typeOf[id] != "Widget").ToArray());

        await SetTenantRoleAsync(TenantRole.Owner);
        await ReadAllPagesAsync(Query, null, groupOf.Keys.ToArray());
    }

    private string[] Expected(params string[] groups) => groupOf
        .Where(pair => pair.Value is { } group && groups.Contains(group))
        .Select(pair => pair.Key)
        .ToArray();

    private Func<string, bool> IsType(string type) => id => typeOf[id] == type;

    private async Task<IReadOnlyList<string>> ReadAllPagesAsync(
        string query,
        string[]? types,
        IReadOnlyCollection<string> expected)
    {
        var seen = new List<string>();
        var pages = (expected.Count + PageSize - 1) / PageSize;
        for (var pageNumber = 1; pageNumber <= pages + 1; pageNumber++)
        {
            var page = await SearchAsync(query, types, pageNumber);
            Assert.Equal(expected.Count, page.TotalCount);
            Assert.Equal(pageNumber <= pages ? Math.Min(PageSize, expected.Count - seen.Count) : 0, page.Ids.Count);
            seen.AddRange(page.Ids);
        }

        Assert.Equal(seen.Count, seen.Distinct().Count());
        Assert.Equal(expected.Order(), seen.Order());
        return seen;
    }

    private async Task<(IReadOnlyList<string> Ids, long TotalCount)> SearchAsync(
        string query,
        string[]? types,
        int pageNumber)
    {
        var route = $"/api/v1/search?query={Uri.EscapeDataString(query)}&pageNumber={pageNumber}&pageSize={PageSize}" +
            string.Concat((types ?? []).Select(type => $"&types={type}"));
        using var response = await Client.GetAsync(route);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{route}: {response.StatusCode} {body}");
        using var document = JsonDocument.Parse(body);
        var ids = document.RootElement
            .GetProperty("items")
            .EnumerateArray()
            .Select(item => item.GetProperty("sourceId").GetString()!)
            .ToArray();
        return (ids, document.RootElement.GetProperty("totalCount").GetInt64());
    }

    private async Task<(IReadOnlyList<string> Ids, long TotalCount)> SearchWithoutScopeAsync(string query)
    {
        groupAccess.Reset(Data.TenantId);
        return await SearchAsync(query, null, 1);
    }

    private async Task ProjectAsync(
        string tenantId,
        SearchSourceType type,
        string sourceId,
        string name,
        string? resourceGroupId,
        bool track = true)
    {
        await WithScopeAsync(services => services.GetRequiredService<CreateSearchProjection>()(
            new SearchProjectionSnapshot(
                new SearchProjectionIdentity(tenantId, type.ResourceTypeId, sourceId),
                name,
                resourceGroupId,
                resourceGroupId is null ? null : "group",
                [
                    new SearchProjectionField(SearchProjectionFieldType.Name, name),
                    new SearchProjectionField(SearchProjectionFieldType.SourceId, sourceId),
                ],
                1)));
        if (!track)
            return;
        groupOf[sourceId] = resourceGroupId;
        typeOf[sourceId] = type.ApiName;
    }

    private async Task WithScopeAsync(Func<IServiceProvider, Task> action)
    {
        await using var scope = ApiServices.CreateAsyncScope();
        await action(scope.ServiceProvider);
    }

    private static string NewId() => ObjectId.GenerateNewId().ToString();

    private async Task SetTenantRoleAsync(TenantRole role)
    {
        var tenant = await Fixture.DbContext.Tenants.Find(t => t.Id == Data.TenantId).SingleAsync();
        await Fixture.DbContext.Tenants.ReplaceOneAsync(
            t => t.Id == Data.TenantId,
            tenant with
            {
                Members = tenant.Members
                    .Select(member => member.UserId == Data.UserId ? member with { Role = role } : member)
                    .ToImmutableList(),
            });
    }
}
