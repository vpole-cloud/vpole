// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceGroups.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

/// <summary>
///     The API contract of a group-owned resource under the resource-group read scope. A feature subclass names
///     its collection route, seeds its documents and lists its by-ID reads and writes; the inherited facts prove
///     list pages and totals, empty and narrowed selections, 404 for hidden resources and their nested reads, 403
///     for an action the group role lacks, unchanged state after rejected writes, creation checks and access
///     changes between requests.
/// </summary>
public abstract class ResourceGroupReadScopeContractTestBase(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    protected const string PermissionRequired = "tenant.authorization.permission-required";
    private const int PerGroup = 3;
    protected const int PageSize = 2;

    protected ResourceGroup VisibleA { get; private set; } = null!;
    protected ResourceGroup Hidden { get; private set; } = null!;
    protected ResourceGroup VisibleC => visibleC;
    private ResourceGroup visibleC = null!;
    private Dictionary<string, string> groupOf = null!;

    protected TestResourceGroupAccess GroupAccess { get; } = new();

    /// <summary>The collection route, such as <c>/api/v1/web-services</c>.</summary>
    protected abstract string CollectionRoute { get; }

    /// <summary>Stores one resource directly and returns its ID.</summary>
    protected abstract Task<string> SeedResourceAsync(string tenantId, string resourceGroupId, string name);

    /// <summary>Counts the tenant's stored resources, to prove a rejected creation wrote nothing.</summary>
    protected abstract Task<long> CountResourcesAsync(string tenantId);

    /// <summary>Every by-ID read of the resource, answered 200 when it is visible.</summary>
    protected abstract IEnumerable<string> ReadRoutes(string resourceId);

    /// <summary>
    ///     By-ID reads of nested children that a visible resource answers with a child-level 404 (for example an
    ///     unknown deployment). A hidden resource must fail earlier, with <see cref="ResourceNotFoundCode" />.
    /// </summary>
    protected virtual IEnumerable<string> NestedReadRoutes(string resourceId) => [];

    /// <summary>The problem code of the resource's own 404, such as <c>web-services.not-found</c>.</summary>
    protected abstract string ResourceNotFoundCode { get; }

    /// <summary>A comparable snapshot of the stored resource and its owned state, to prove a rejected write changed nothing.</summary>
    protected abstract Task<string> StoredStateAsync(string tenantId, string resourceId);

    /// <summary>Every by-ID write, with a body that passes request validation.</summary>
    protected abstract IEnumerable<GuardedAction> Writes(string resourceId);

    /// <summary>A write that, once authorized, ends in neither 403 nor 404 (for example a stale-revision conflict).</summary>
    protected abstract GuardedAction ProbeWrite(string resourceId);

    /// <summary>A valid creation request in the group.</summary>
    protected abstract GuardedAction Create(string resourceGroupId);

    /// <summary>A creation that names its group answers "not found" for a hidden one, as for a missing one.</summary>
    protected virtual bool CreatesByGroupName => false;

    /// <summary>Whether the list accepts a <c>resourceGroupId</c> filter that narrows the scope.</summary>
    protected virtual bool ListFiltersByResourceGroup => true;

    protected override void ConfigureTestServices(IServiceCollection services) => GroupAccess.ReplaceIn(services);

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        VisibleA = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("visible-a"));
        Hidden = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("hidden-b"));
        visibleC = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("visible-c"));
        groupOf = new Dictionary<string, string>(StringComparer.Ordinal);

        // Similar names in every group and in another tenant, so only the scope can tell them apart.
        foreach (var group in new[] { VisibleA, Hidden, visibleC })
            for (var index = 0; index < PerGroup; index++)
                groupOf[await SeedResourceAsync(Data.TenantId, group.Id, $"svc-{index}-{group.Name}")] = group.Id;

        var otherTenant = ObjectId.GenerateNewId().ToString();
        for (var index = 0; index < PerGroup; index++)
            await SeedResourceAsync(otherTenant, VisibleA.Id, $"svc-{index}-{VisibleA.Name}");
    }

    [Fact]
    public async Task Items_and_totals_agree_on_every_page_for_mixed_visible_and_hidden_groups()
    {
        GroupAccess.Select(Data.TenantId, VisibleA.Id, visibleC.Id);
        var expected = IdsIn(VisibleA.Id, visibleC.Id);

        var seen = await ReadAllPagesAsync(null, expected.Count);

        Assert.Equal(expected.Order(), seen.Order());
    }

    [Fact]
    public async Task All_groups_cover_the_whole_tenant_and_nothing_else()
    {
        var seen = await ReadAllPagesAsync(null, groupOf.Count);

        Assert.Equal(groupOf.Keys.Order(), seen.Order());
    }

    /// <summary>Without a readable group the caller holds the list permission nowhere, so the list is forbidden.</summary>
    [Fact]
    public async Task An_empty_selection_forbids_the_list_and_finds_nothing_by_id()
    {
        GroupAccess.Select(Data.TenantId);

        using (var list = await Client.GetAsync($"{CollectionRoute}?pageNumber=1&pageSize={PageSize}"))
        {
            var body = await list.Content.ReadAsStringAsync();
            Assert.True(list.StatusCode == HttpStatusCode.Forbidden, $"{list.StatusCode} {body}");
            Assert.Contains(PermissionRequired, body);
            Assert.DoesNotContain("\"items\"", body);
        }

        foreach (var id in groupOf.Keys)
        foreach (var route in ReadRoutes(id))
            await AssertNotFoundAsync(HttpMethod.Get, route);
    }

    [Fact]
    public async Task A_group_filter_narrows_the_scope_and_never_reaches_a_hidden_group()
    {
        if (!ListFiltersByResourceGroup)
            return;
        GroupAccess.Select(Data.TenantId, VisibleA.Id, visibleC.Id);

        var narrowed = await ReadAllPagesAsync(visibleC.Id, PerGroup);
        Assert.Equal(IdsIn(visibleC.Id).Order(), narrowed.Order());

        var hiddenPage = await ReadPageAsync(1, Hidden.Id);
        Assert.Empty(hiddenPage.Ids);
        Assert.Equal(0, hiddenPage.TotalCount);
    }

    [Fact]
    public async Task Hidden_resources_are_not_found_for_every_read_and_write()
    {
        GroupAccess.Select(Data.TenantId, VisibleA.Id);

        foreach (var id in IdsIn(Hidden.Id, visibleC.Id))
        {
            var before = await StoredStateAsync(Data.TenantId, id);
            foreach (var route in ReadRoutes(id))
                await AssertNotFoundAsync(HttpMethod.Get, route);
            foreach (var route in NestedReadRoutes(id))
                Assert.Contains(ResourceNotFoundCode, await AssertNotFoundAsync(HttpMethod.Get, route));
            foreach (var write in Writes(id))
                await AssertNotFoundAsync(new HttpMethod(write.Method), write.Route, write.Body);
            Assert.Equal(before, await StoredStateAsync(Data.TenantId, id));
        }
    }

    [Fact]
    public async Task Visible_resources_are_readable_but_forbid_actions_the_group_role_lacks()
    {
        // The tenant role (Owner) passes the operation check; the Viewer role in the stored group decides.
        GroupAccess.Grant(
            Data.TenantId,
            new Dictionary<string, TenantRole> { [VisibleA.Id] = TenantRole.Viewer });

        foreach (var id in IdsIn(VisibleA.Id))
        {
            foreach (var route in ReadRoutes(id))
            {
                using var response = await Client.GetAsync(route);
                Assert.True(
                    response.StatusCode == HttpStatusCode.OK,
                    $"{route}: {await response.Content.ReadAsStringAsync()}");
            }

            foreach (var route in NestedReadRoutes(id))
                Assert.DoesNotContain(ResourceNotFoundCode, await AssertNotFoundAsync(HttpMethod.Get, route));

            var before = await StoredStateAsync(Data.TenantId, id);
            foreach (var write in Writes(id).Where(write => write.MinimumRole > TenantRole.Viewer))
                await AssertForbiddenAsync(write);
            Assert.Equal(before, await StoredStateAsync(Data.TenantId, id));
        }
    }

    [Fact]
    public async Task Creating_in_a_group_without_the_permission_is_rejected_before_any_write()
    {
        GroupAccess.Grant(
            Data.TenantId,
            new Dictionary<string, TenantRole> { [VisibleA.Id] = TenantRole.Viewer });
        var before = await CountResourcesAsync(Data.TenantId);

        await AssertForbiddenAsync(Create(VisibleA.Id));
        var hidden = Create(Hidden.Id);
        if (CreatesByGroupName)
            await AssertNotFoundAsync(new HttpMethod(hidden.Method), hidden.Route, hidden.Body);
        else
            await AssertForbiddenAsync(hidden);

        Assert.Equal(before, await CountResourcesAsync(Data.TenantId));
    }

    [Fact]
    public async Task Access_changes_apply_to_the_next_request()
    {
        var id = IdsIn(VisibleA.Id)[0];
        var probe = ProbeWrite(id);
        var read = ReadRoutes(id).First();

        GroupAccess.Grant(
            Data.TenantId,
            new Dictionary<string, TenantRole> { [VisibleA.Id] = TenantRole.Viewer });
        await AssertForbiddenAsync(probe);

        GroupAccess.Grant(
            Data.TenantId,
            new Dictionary<string, TenantRole> { [VisibleA.Id] = TenantRole.Member });
        await AssertAuthorizedAsync(probe);

        GroupAccess.Select(Data.TenantId, visibleC.Id);
        await AssertNotFoundAsync(HttpMethod.Get, read);

        GroupAccess.Reset(Data.TenantId);
        await SetTenantRoleAsync(TenantRole.Viewer);
        using (var visible = await Client.GetAsync(read))
            Assert.Equal(HttpStatusCode.OK, visible.StatusCode);
        await AssertForbiddenAsync(probe);

        await SetTenantRoleAsync(TenantRole.Owner);
        await AssertAuthorizedAsync(probe);
    }

    protected IReadOnlyList<string> IdsIn(params string[] groups) =>
        groupOf.Where(pair => groups.Contains(pair.Value)).Select(pair => pair.Key).ToArray();

    /// <summary>
    ///     Reads every page of the list and returns the IDs in order, asserting that each page and total agree with
    ///     <paramref name="expectedTotal" />. A list without numbered pages and totals overrides it.
    /// </summary>
    protected virtual async Task<IReadOnlyList<string>> ReadAllPagesAsync(string? resourceGroupId, int expectedTotal)
    {
        var seen = new List<string>();
        var pages = (expectedTotal + PageSize - 1) / PageSize;
        for (var pageNumber = 1; pageNumber <= pages + 1; pageNumber++)
        {
            var page = await ReadPageAsync(pageNumber, resourceGroupId);
            Assert.Equal(expectedTotal, page.TotalCount);
            Assert.Equal(pageNumber <= pages ? Math.Min(PageSize, expectedTotal - seen.Count) : 0, page.Ids.Count);
            seen.AddRange(page.Ids);
        }

        Assert.Equal(seen.Count, seen.Distinct().Count());
        return seen;
    }

    private async Task<(IReadOnlyList<string> Ids, long TotalCount)> ReadPageAsync(
        int pageNumber,
        string? resourceGroupId)
    {
        var route = $"{CollectionRoute}?pageNumber={pageNumber}&pageSize={PageSize}" +
            (resourceGroupId is null ? "" : $"&resourceGroupId={resourceGroupId}");
        using var response = await Client.GetAsync(route);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{route}: {body}");
        using var document = JsonDocument.Parse(body);
        var ids = document.RootElement.GetProperty("items")
            .EnumerateArray()
            .Select(item => item.GetProperty("id").GetString()!)
            .ToArray();
        return (ids, document.RootElement.GetProperty("totalCount").GetInt64());
    }

    protected async Task<string> AssertNotFoundAsync(HttpMethod method, string route, object? body = null)
    {
        using var response = await SendAsync(method, route, body);
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == HttpStatusCode.NotFound,
            $"{method} {route}: {response.StatusCode} {content}");
        return content;
    }

    protected async Task AssertForbiddenAsync(GuardedAction action)
    {
        using var response = await SendAsync(new HttpMethod(action.Method), action.Route, action.Body);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{action}: {response.StatusCode} {body}");
        Assert.Contains(PermissionRequired, body);
        Assert.Contains(action.Permission, body);
    }

    private async Task AssertAuthorizedAsync(GuardedAction action)
    {
        using var response = await SendAsync(new HttpMethod(action.Method), action.Route, action.Body);
        Assert.True(
            response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.NotFound),
            $"{action}: {response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    protected Task<HttpResponseMessage> SendAsync(HttpMethod method, string route, object? body)
    {
        var request = new HttpRequestMessage(method, route);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return Client.SendAsync(request);
    }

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
