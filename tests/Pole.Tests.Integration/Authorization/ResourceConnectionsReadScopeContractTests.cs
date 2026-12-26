// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Request;
using Pole.Features.ResourceConnections.Application;
using Pole.Features.ResourceConnections.Application.Endpoints;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceGroups.Domain;
using Pole.Tests.Integration.Infrastructure;
using Pole.Workloads;
using Xunit;
using Xunit.Sdk;

namespace Pole.Tests.Integration.Authorization;

/// <summary>
///     Resource connections under the resource-group read scope. A connection stores its source's and its
///     destination's groups when it is created and belongs to both: lists and totals show only connections whose two
///     groups are readable, a connection with either group hidden is the same 404 as a missing one, and every action
///     needs its permission in both groups. Creation and endpoint discovery are authorized in the group of each
///     resource they name.
/// </summary>
[Collection(IntegrationTestCollection.Tenant3)]
public sealed class ResourceConnectionsReadScopeContractTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private const string Route = "/api/v1/resource-connections";
    private const string NotFound = "resource-connections.not-found";
    private const string PermissionRequired = "tenant.authorization.permission-required";
    private const int PageSize = 2;

    private readonly TestResourceGroupAccess groupAccess = new();
    private readonly Dictionary<string, Resources> resources = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Source, string Destination), List<string>> connections = [];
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
            resources[group.Id] = await SeedResourcesAsync(Data.TenantId, group);

        // Connections within one group and across groups, in both directions.
        await ConnectAsync(visibleA, visibleA, 2);
        await ConnectAsync(visibleC, visibleC, 1);
        await ConnectAsync(hidden, hidden, 1);
        await ConnectAsync(visibleA, hidden, 1);
        await ConnectAsync(hidden, visibleA, 1);
        await ConnectAsync(visibleA, visibleC, 1);
        await ConnectAsync(visibleC, visibleA, 1);

        // The same shape in another tenant and visible groups, which no scope reaches.
        var foreign = await SeedResourcesAsync(ObjectId.GenerateNewId().ToString(), visibleA);
        await Fixture.Database.InsertResourceConnectionAsync(
            foreign.TenantId,
            "foreign",
            foreign.WebServiceId,
            visibleA.Id,
            foreign.RedisId,
            visibleA.Id);
    }

    [Fact]
    public async Task Items_and_totals_count_only_connections_whose_two_groups_are_readable()
    {
        groupAccess.Select(Data.TenantId, visibleA.Id, visibleC.Id);
        var expected = Between(visibleA, visibleA)
            .Concat(Between(visibleC, visibleC))
            .Concat(Between(visibleA, visibleC))
            .Concat(Between(visibleC, visibleA))
            .ToArray();
        Assert.Equal(expected.Order(), (await ReadAllPagesAsync("", expected.Length)).Order());

        groupAccess.Select(Data.TenantId, visibleA.Id);
        Assert.Equal(Between(visibleA, visibleA).Order(), (await ReadAllPagesAsync("", 2)).Order());

        // The source filter narrows the scope; it never reaches the connections to a hidden destination.
        var source = $"&sourceResourceType=pole%2Fweb-service&sourceResourceId={resources[visibleA.Id].WebServiceId}";
        Assert.Equal(Between(visibleA, visibleA).Order(), (await ReadAllPagesAsync(source, 2)).Order());

        groupAccess.Reset(Data.TenantId);
        var all = connections.Values.SelectMany(ids => ids).ToArray();
        Assert.Equal(all.Order(), (await ReadAllPagesAsync("", all.Length)).Order());
    }

    [Fact]
    public async Task A_group_lists_only_its_connections_whose_other_end_is_readable()
    {
        groupAccess.Select(Data.TenantId, visibleA.Id, visibleC.Id);
        var expected = Between(visibleA, visibleA)
            .Concat(Between(visibleA, visibleC))
            .Concat(Between(visibleC, visibleA))
            .ToArray();

        var (all, body) = await GroupPageAsync(visibleA.Id.ToUpperInvariant(), 1, 200);
        Assert.Equal(expected.Order(), all.Items.Select(item => item.Id).Order());
        Assert.Equal(expected.Length, all.TotalCount);
        var across = all.Items.Single(item => item.Id == Between(visibleA, visibleC).Single());
        Assert.Equal(
            new ConnectedResourceDto(
                "pole/web-service",
                resources[visibleA.Id].WebServiceId,
                "source-visible-a",
                visibleA.Id),
            across.Source);
        Assert.Equal(
            new ConnectedResourceDto("pole/redis", resources[visibleC.Id].RedisId, "cache-visible-c", visibleC.Id),
            across.Destination);
        Assert.DoesNotContain(hidden.Id, body);
        Assert.DoesNotContain(hidden.Name, body);
        Assert.DoesNotContain("target", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("namespace", body, StringComparison.OrdinalIgnoreCase);

        // Every page agrees with the total and repeats nothing.
        var paged = new List<string>();
        for (var page = 1; page <= 3; page++)
        {
            var (part, _) = await GroupPageAsync(visibleA.Id, page, 2);
            Assert.Equal(expected.Length, part.TotalCount);
            paged.AddRange(part.Items.Select(item => item.Id));
        }

        Assert.Equal(expected.Order(), paged.Order());

        // A reader of one group does not learn that it is connected to others, not even from the total.
        groupAccess.Select(Data.TenantId, visibleA.Id);
        var (own, _) = await GroupPageAsync(visibleA.Id, 1, 200);
        Assert.Equal(Between(visibleA, visibleA).Order(), own.Items.Select(item => item.Id).Order());
        Assert.Equal(2, own.TotalCount);
    }

    [Fact]
    public async Task A_hidden_group_and_a_missing_one_have_the_same_empty_page()
    {
        groupAccess.Select(Data.TenantId, visibleA.Id);

        var (_, hiddenPage) = await GroupPageAsync(hidden.Id, 1, 20);
        var (missing, missingPage) = await GroupPageAsync(GuardedAction.NewId(), 1, 20);

        Assert.Equal(missingPage, hiddenPage);
        Assert.Equal(0, missing.TotalCount);
        Assert.Empty(missing.Items);

        groupAccess.Select(Data.TenantId);
        await AssertForbiddenAsync(
            HttpMethod.Get,
            GroupRoute(visibleA.Id, 1, 20),
            null,
            ResourceConnectionsPermissions.Read);
    }

    [Theory]
    [InlineData(0, 20)]
    [InlineData(1, 0)]
    [InlineData(1, 201)]
    public async Task A_page_of_group_connections_is_bounded(int pageNumber, int pageSize)
    {
        using var response = await Client.GetAsync(GroupRoute(visibleA.Id, pageNumber, pageSize));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task A_connection_that_fails_in_one_place_is_failed_with_its_reason()
    {
        var id = Between(visibleA, visibleC).Single();
        var stored = Fixture.Database.ResourceConnections();
        var connection = await stored.Find(item => item.Id == id).SingleAsync();
        var place = ((ActiveResourceConnection)connection.Lifecycle).Target.Snapshot;
        Assert.Equal(("Pending", null), await StateAsync());

        // The policy moved to another namespace: it is applied there, but the old one could not be removed.
        var refreshed = connection.RefreshResolvedTarget(place with { DestinationNamespace = "moved" });
        var moved = Changed(refreshed.RecordApplied(refreshed.Generation, DateTime.UtcNow).Value);
        var old = ((ActiveResourceConnection)moved.Lifecycle).RetiringTargets.Single();
        await SaveAsync(
            Changed(
                moved.RecordCleanupFailure(
                        old.Snapshot.PolicyLocation,
                        moved.Generation,
                        "KubernetesForbidden",
                        DateTime.UtcNow)
                    .Value));
        Assert.Equal(("Failed", "KubernetesForbidden"), await StateAsync());

        await SaveAsync(Changed(connection.RecordApplied(connection.Generation, DateTime.UtcNow).Value));
        Assert.Equal(("Applied", null), await StateAsync());

        await SaveAsync(connection.BeginDeletion(DateTime.UtcNow));
        Assert.Equal(("Deleting", null), await StateAsync());

        static ResourceConnection Changed(object? outcome) => outcome switch
        {
            ConnectionApplyRecorded applied => applied.Connection,
            ConnectionCleanupRecorded cleaned => cleaned.Connection,
            _ => throw new XunitException($"The connection did not change: {outcome}."),
        };

        Task SaveAsync(ResourceConnection value) => stored.ReplaceOneAsync(item => item.Id == id, value);

        async Task<(string Status, string? FailureCode)> StateAsync()
        {
            var item = (await GroupPageAsync(visibleA.Id, 1, 200)).Page.Items.Single(item => item.Id == id);
            return (item.Status, item.FailureCode);
        }
    }

    [Fact]
    public async Task Without_a_readable_group_the_list_is_forbidden_and_nothing_is_found_by_id()
    {
        groupAccess.Select(Data.TenantId);

        using (var list = await Client.GetAsync($"{Route}?pageNumber=1&pageSize={PageSize}"))
        {
            var body = await list.Content.ReadAsStringAsync();
            Assert.True(list.StatusCode == HttpStatusCode.Forbidden, body);
            Assert.Contains(ResourceConnectionsPermissions.Read, body);
        }

        foreach (var id in connections.Values.SelectMany(ids => ids))
            Assert.Contains(NotFound, await AssertNotFoundAsync(HttpMethod.Get, $"{Route}/{id}"));
    }

    [Fact]
    public async Task A_connection_with_either_group_hidden_is_not_found_and_unchanged()
    {
        groupAccess.Select(Data.TenantId, visibleA.Id, visibleC.Id);

        foreach (var id in Between(hidden, hidden).Concat(Between(visibleA, hidden)).Concat(Between(hidden, visibleA)))
        {
            var before = await StoredStateAsync(id);
            var read = await AssertNotFoundAsync(HttpMethod.Get, $"{Route}/{id}");
            var delete = await AssertNotFoundAsync(HttpMethod.Delete, $"{Route}/{await NameAsync(id)}");
            Assert.Contains(NotFound, read);
            // A hidden and a missing connection answer alike, and the answer names no group.
            Assert.Equal(
                Problem(read),
                Problem(await AssertNotFoundAsync(HttpMethod.Get, $"{Route}/{GuardedAction.NewId()}")));
            Assert.Equal(Problem(delete), Problem(await AssertNotFoundAsync(HttpMethod.Delete, $"{Route}/missing")));
            Assert.DoesNotContain(hidden.Id, read + delete);
            Assert.Equal(before, await StoredStateAsync(id));
        }
    }

    [Fact]
    public async Task Deleting_needs_the_permission_in_both_groups()
    {
        groupAccess.Grant(
            Data.TenantId,
            new Dictionary<string, TenantRole>
                { [visibleA.Id] = TenantRole.Member, [visibleC.Id] = TenantRole.Viewer });

        foreach (var id in Between(visibleA, visibleC).Concat(Between(visibleC, visibleA)))
        {
            using (var read = await Client.GetAsync($"{Route}/{id}"))
                Assert.True(read.StatusCode == HttpStatusCode.OK, await read.Content.ReadAsStringAsync());
            var before = await StoredStateAsync(id);
            await AssertForbiddenAsync(
                HttpMethod.Delete,
                $"{Route}/{await NameAsync(id)}",
                null,
                ResourceConnectionsPermissions.Delete);
            Assert.Equal(before, await StoredStateAsync(id));
        }

        groupAccess.Grant(
            Data.TenantId,
            new Dictionary<string, TenantRole>
                { [visibleA.Id] = TenantRole.Member, [visibleC.Id] = TenantRole.Member });
        var granted = Between(visibleA, visibleC).Single();
        using var accepted = await Client.DeleteAsync($"{Route}/{await NameAsync(granted)}");
        Assert.True(accepted.StatusCode == HttpStatusCode.Accepted, await accepted.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Creating_needs_write_in_the_source_and_destination_groups()
    {
        var before = await Fixture.Database
            .ResourceConnections()
            .CountDocumentsAsync(item => item.TenantId == Data.TenantId);

        groupAccess.Grant(
            Data.TenantId,
            new Dictionary<string, TenantRole>
                { [visibleA.Id] = TenantRole.Member, [visibleC.Id] = TenantRole.Viewer });
        await AssertForbiddenAsync(
            HttpMethod.Post,
            Route,
            CreateBody(visibleA, visibleC),
            ResourceConnectionsPermissions.Write);
        await AssertForbiddenAsync(
            HttpMethod.Post,
            Route,
            CreateBody(visibleC, visibleA),
            ResourceConnectionsPermissions.Write);

        // A resource in a hidden group is its owner's own 404, like a missing one, and names no group.
        groupAccess.Grant(Data.TenantId, new Dictionary<string, TenantRole> { [visibleA.Id] = TenantRole.Member });
        var hiddenDestination = await AssertNotFoundAsync(HttpMethod.Post, Route, CreateBody(visibleA, hidden));
        Assert.Contains("redis-services.not-found", hiddenDestination);
        var hiddenSource = await AssertNotFoundAsync(HttpMethod.Post, Route, CreateBody(hidden, visibleA));
        Assert.Contains("web-services.not-found", hiddenSource);
        Assert.DoesNotContain(hidden.Id, hiddenDestination + hiddenSource);

        Assert.Equal(
            before,
            await Fixture.Database.ResourceConnections().CountDocumentsAsync(item => item.TenantId == Data.TenantId));
    }

    [Fact]
    public async Task Endpoint_discovery_reads_the_destination_and_the_named_source_in_their_groups()
    {
        groupAccess.Grant(Data.TenantId, new Dictionary<string, TenantRole> { [visibleA.Id] = TenantRole.Viewer });

        using (var visible = await Client.GetAsync(Discovery(visibleA, visibleA)))
            Assert.True(visible.StatusCode == HttpStatusCode.OK, await visible.Content.ReadAsStringAsync());
        Assert.Contains(
            "redis-services.not-found",
            await AssertNotFoundAsync(HttpMethod.Get, Discovery(hidden, visibleA)));
        Assert.Contains(
            "web-services.not-found",
            await AssertNotFoundAsync(HttpMethod.Get, Discovery(visibleA, hidden)));

        groupAccess.Select(Data.TenantId);
        using var none = await Client.GetAsync(Discovery(visibleA, visibleA));
        Assert.Equal(HttpStatusCode.NotFound, none.StatusCode);
    }

    private async Task<Resources> SeedResourcesAsync(string tenantId, ResourceGroup group)
    {
        var service = await Fixture.DbContext.InsertWebServiceAsync(
            Data.SeedWebService(group.Id, tenantId, $"source-{group.Name}", GuardedAction.NewId()));
        var redis = await Fixture.Database.InsertRedisAsync(
            tenantId,
            group.Id,
            $"cache-{group.Name}",
            ObjectId.GenerateNewId().ToString());
        foreach (var (type, id, name) in new[]
                 {
                     ("pole/web-service", service.Id, service.Name), ("pole/redis", redis.Id, redis.Name),
                 })
            await Fixture.DbContext.ResourceRegistrations.InsertOneAsync(
                ResourceRegistrationFactory.Create(
                    tenantId,
                    group.Id,
                    ResourceTypeId.Create(type),
                    id,
                    name,
                    owningPluginId: null,
                    new ResourceRegistrationFactory.CreateOptions(
                        ObjectId.GenerateNewId().ToString(),
                        DateTime.UtcNow)));
        return new Resources(tenantId, service.Id, redis.Id);
    }

    private async Task ConnectAsync(
        ResourceGroup source,
        ResourceGroup destination,
        int count)
    {
        var ids = connections.TryGetValue((source.Id, destination.Id), out var existing) ? existing : [];
        connections[(source.Id, destination.Id)] = ids;
        for (var index = 0; index < count; index++)
        {
            var connection = await Fixture.Database.InsertResourceConnectionAsync(
                Data.TenantId,
                $"c-{ObjectId.GenerateNewId().ToString()[^10..]}",
                resources[source.Id].WebServiceId,
                source.Id,
                resources[destination.Id].RedisId,
                destination.Id);
            ids.Add(connection.Id);
        }
    }

    private IReadOnlyList<string> Between(ResourceGroup source, ResourceGroup destination) =>
        connections.GetValueOrDefault((source.Id, destination.Id)) ?? [];

    private static object CreateBody(ResourceGroup source, ResourceGroup destination) => new
    {
        name = $"new-{ObjectId.GenerateNewId().ToString()[^10..]}",
        source = new { kind = "WebService", name = $"source-{source.Name}" },
        destination = new { kind = "RedisService", name = $"cache-{destination.Name}" },
        endpoint = "redis",
    };

    private string Discovery(ResourceGroup destination, ResourceGroup source) =>
        $"{Route}/endpoints?resourceType=pole%2Fredis&resourceId={resources[destination.Id].RedisId}" +
        $"&sourceResourceType=pole%2Fweb-service&sourceResourceId={resources[source.Id].WebServiceId}";

    private async Task<string> NameAsync(string id) =>
        (await Fixture.Database.ResourceConnections().Find(item => item.Id == id).SingleAsync()).Name;

    private async Task<string> StoredStateAsync(string id)
    {
        var connection
            = await Fixture.Database.ResourceConnections().Find(item => item.Id == id).SingleOrDefaultAsync();
        return $"revision={connection?.Revision};generation={connection?.Generation};" +
            $"lifecycle={connection?.Lifecycle.GetType().Name}";
    }

    /// <summary>Reads every page, asserting that each page and its total agree with <paramref name="expectedTotal" />.</summary>
    private async Task<IReadOnlyList<string>> ReadAllPagesAsync(string query, int expectedTotal)
    {
        var seen = new List<string>();
        var pages = (expectedTotal + PageSize - 1) / PageSize;
        for (var pageNumber = 1; pageNumber <= pages + 1; pageNumber++)
        {
            var route = $"{Route}?pageNumber={pageNumber}&pageSize={PageSize}{query}";
            using var response = await Client.GetAsync(route);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{route}: {body}");
            using var document = JsonDocument.Parse(body);
            var ids = document.RootElement
                .GetProperty("items")
                .EnumerateArray()
                .Select(item => item.GetProperty("id").GetString()!)
                .ToArray();
            Assert.Equal(expectedTotal, document.RootElement.GetProperty("totalCount").GetInt64());
            Assert.Equal(pageNumber <= pages ? Math.Min(PageSize, expectedTotal - seen.Count) : 0, ids.Length);
            seen.AddRange(ids);
        }

        Assert.Equal(seen.Count, seen.Distinct().Count());
        return seen;
    }

    private static string GroupRoute(
        string resourceGroupId,
        int pageNumber,
        int pageSize) =>
        $"/api/v1/resource-groups/{resourceGroupId}/connections?pageNumber={pageNumber}&pageSize={pageSize}";

    private async Task<(PaginatedResponse<ResourceGroupConnectionDto> Page, string Body)> GroupPageAsync(
        string resourceGroupId,
        int pageNumber,
        int pageSize)
    {
        using var response = await Client.GetAsync(GroupRoute(resourceGroupId, pageNumber, pageSize));
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode} {body}");
        return (
            JsonSerializer.Deserialize<PaginatedResponse<ResourceGroupConnectionDto>>(body, JsonSerializerOptions.Web)!,
            body);
    }

    private static string Problem(string body)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("code").GetString() + "|" +
            document.RootElement.GetProperty("title").GetString();
    }

    private async Task<string> AssertNotFoundAsync(
        HttpMethod method,
        string route,
        object? body = null)
    {
        using var response = await SendAsync(method, route, body);
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == HttpStatusCode.NotFound,
            $"{method} {route}: {response.StatusCode} {content}");
        return content;
    }

    private async Task AssertForbiddenAsync(
        HttpMethod method,
        string route,
        object? body,
        string permission)
    {
        using var response = await SendAsync(method, route, body);
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == HttpStatusCode.Forbidden,
            $"{method} {route}: {response.StatusCode} {content}");
        Assert.Contains(PermissionRequired, content);
        Assert.Contains(permission, content);
    }

    private Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string route,
        object? body)
    {
        var request = new HttpRequestMessage(method, route);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return Client.SendAsync(request);
    }

    private sealed record Resources(
        string TenantId,
        string WebServiceId,
        string RedisId
    );
}
