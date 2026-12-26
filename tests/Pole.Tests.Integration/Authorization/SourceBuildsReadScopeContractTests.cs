// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.SourceBuilds.Application;
using Pole.Features.SourceBuilds.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

/// <summary>
///     Build configurations and jobs under the resource-group read scope. Each stores its WebService's group when it
///     is created: lists show only visible groups with agreeing pages and totals, every by-ID read and action on a
///     hidden one is the same 404 as a missing one, a visible one needs the action's permission in its group, and a
///     job keeps its group after its WebService is deleted.
/// </summary>
[Collection(IntegrationTestCollection.Tenant4)]
public sealed class SourceBuildsReadScopeContractTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private const string Configurations = "/api/v1/source-build-configurations";
    private const string Jobs = "/api/v1/source-build-jobs";
    private const string ConfigurationNotFound = "source-builds.configurations.not-found";
    private const string JobNotFound = "source-builds.jobs.not-found";
    private const string PermissionRequired = "tenant.authorization.permission-required";
    private const long StaleRevision = 999;
    private const int PerGroup = 2;
    private const int PageSize = 2;

    private readonly TestResourceGroupAccess groupAccess = new();
    private readonly List<Seeded> seeded = [];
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
                seeded.Add(await SeedAsync(Data.TenantId, group.Id, $"build-{index}-{group.Name}"));

        // The same shapes in another tenant and a visible group, which no scope reaches.
        await SeedAsync(ObjectId.GenerateNewId().ToString(), visibleA.Id, "foreign");
    }

    [Fact]
    public async Task Lists_show_only_the_visible_groups_and_job_pages_agree_with_their_totals()
    {
        groupAccess.Select(Data.TenantId, visibleA.Id, visibleC.Id);
        var visible = In(visibleA.Id, visibleC.Id);

        Assert.Equal(visible.Select(item => item.ConfigurationId).Order(), (await ConfigurationIdsAsync()).Order());
        Assert.Equal(visible.Select(item => item.JobId).Order(), (await JobIdsAsync(visible.Count)).Order());

        groupAccess.Reset(Data.TenantId);
        Assert.Equal(seeded.Select(item => item.ConfigurationId).Order(), (await ConfigurationIdsAsync()).Order());
        Assert.Equal(seeded.Select(item => item.JobId).Order(), (await JobIdsAsync(seeded.Count)).Order());
    }

    [Fact]
    public async Task Without_a_readable_group_both_lists_are_forbidden()
    {
        groupAccess.Select(Data.TenantId);

        foreach (var route in new[] { Configurations, $"{Jobs}?pageNumber=1&pageSize={PageSize}" })
        {
            using var response = await Client.GetAsync(route);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{route}: {body}");
            Assert.Contains(PermissionRequired, body);
            Assert.Contains(SourceBuildsPermissions.Read, body);
        }
    }

    [Fact]
    public async Task Hidden_configurations_and_jobs_are_not_found_for_every_read_and_action()
    {
        groupAccess.Select(Data.TenantId, visibleA.Id);

        foreach (var item in In(hidden.Id, visibleC.Id))
        {
            var before = await StoredStateAsync(item);
            foreach (var route in ReadRoutes(item))
                Assert.Contains(JobNotFound, await AssertNotFoundAsync(HttpMethod.Get, route, null));
            foreach (var action in Actions(item))
                Assert.Contains(
                    ConfigurationNotFound,
                    await AssertNotFoundAsync(new HttpMethod(action.Method), action.Route, action.Body));
            Assert.Equal(before, await StoredStateAsync(item));
        }
    }

    [Fact]
    public async Task Visible_builds_are_readable_and_actions_need_their_permission_in_its_group()
    {
        groupAccess.Grant(Data.TenantId, new Dictionary<string, TenantRole> { [visibleA.Id] = TenantRole.Viewer });

        foreach (var item in In(visibleA.Id))
        {
            foreach (var route in ReadRoutes(item))
            {
                using var response = await Client.GetAsync(route);
                Assert.True(
                    response.StatusCode == HttpStatusCode.OK,
                    $"{route}: {await response.Content.ReadAsStringAsync()}");
            }

            var before = await StoredStateAsync(item);
            foreach (var action in Actions(item))
                await AssertForbiddenAsync(action);
            Assert.Equal(before, await StoredStateAsync(item));
        }

        // A Member passes authorization: a stale revision is then the configuration's own conflict.
        groupAccess.Grant(Data.TenantId, new Dictionary<string, TenantRole> { [visibleA.Id] = TenantRole.Member });
        var update = Actions(In(visibleA.Id)[0]).First();
        using var stale = await SendAsync(new HttpMethod(update.Method), update.Route, update.Body);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
    }

    [Fact]
    public async Task Creating_a_configuration_is_authorized_in_its_web_services_group()
    {
        var hiddenService = await Fixture.DbContext.InsertWebServiceAsync(
            Data.SeedWebService(hidden.Id, Data.TenantId, "hidden-target", GuardedAction.NewId()));
        var visibleService = await Fixture.DbContext.InsertWebServiceAsync(
            Data.SeedWebService(visibleA.Id, Data.TenantId, "visible-target", GuardedAction.NewId()));
        var before = await Fixture.DbContext.SourceBuildConfigurations.CountDocumentsAsync(item =>
            item.TenantId == Data.TenantId);
        groupAccess.Grant(Data.TenantId, new Dictionary<string, TenantRole> { [visibleA.Id] = TenantRole.Member });

        // A hidden WebService is the WebService's own 404, like a missing one, and names no group.
        var hiddenTarget = await AssertNotFoundAsync(HttpMethod.Post, Configurations, CreateBody(hiddenService.Id));
        Assert.Contains("web-services.not-found", hiddenTarget);
        Assert.DoesNotContain(hidden.Id, hiddenTarget);
        Assert.Contains(
            "web-services.not-found",
            await AssertNotFoundAsync(HttpMethod.Post, Configurations, CreateBody(GuardedAction.NewId())));

        groupAccess.Grant(Data.TenantId, new Dictionary<string, TenantRole> { [visibleA.Id] = TenantRole.Viewer });
        await AssertForbiddenAsync(
            new GuardedAction(
                "create configuration",
                "POST",
                Configurations,
                SourceBuildsPermissions.Write,
                TenantRole.Member,
                CreateBody(visibleService.Id)));

        Assert.Equal(
            before,
            await Fixture.DbContext.SourceBuildConfigurations.CountDocumentsAsync(item =>
                item.TenantId == Data.TenantId));
    }

    /// <summary>History outlives the WebService: a job stays in its stored group, readable and hidden as before.</summary>
    [Fact]
    public async Task Jobs_keep_their_group_after_their_web_service_is_deleted()
    {
        var item = In(visibleA.Id)[0];
        await Fixture.Database.WebServices().DeleteOneAsync(service => service.Id == item.WebServiceId);
        await Fixture.DbContext.SourceBuildConfigurations.DeleteOneAsync(row => row.Id == item.ConfigurationId);

        groupAccess.Select(Data.TenantId, visibleA.Id);
        Assert.Contains(item.JobId, await JobIdsAsync(PerGroup));
        foreach (var route in ReadRoutes(item))
        {
            using var response = await Client.GetAsync(route);
            Assert.True(
                response.StatusCode == HttpStatusCode.OK,
                $"{route}: {await response.Content.ReadAsStringAsync()}");
        }

        groupAccess.Select(Data.TenantId, visibleC.Id);
        Assert.DoesNotContain(item.JobId, await JobIdsAsync(PerGroup));
        foreach (var route in ReadRoutes(item))
            Assert.Contains(JobNotFound, await AssertNotFoundAsync(HttpMethod.Get, route, null));
    }

    private async Task<Seeded> SeedAsync(
        string tenantId,
        string resourceGroupId,
        string name)
    {
        var service = await Fixture.DbContext.InsertWebServiceAsync(
            Data.SeedWebService(resourceGroupId, tenantId, name, GuardedAction.NewId()));
        var configuration = SourceBuildConfigurationFactory.Create(
            tenantId,
            resourceGroupId,
            name,
            ObjectId.GenerateNewId().ToString(),
            service.Id,
            new SourceBuildRecipe("FROM scratch"),
            new ManualSourceBuildConfigurationOrigin(Data.UserId),
            SourceBuildConfigurationFactory.DefaultOptions);
        await Fixture.DbContext.SourceBuildConfigurations.InsertOneAsync(configuration);
        var job = SourceBuildJobFactory.CreateManual(
            tenantId,
            resourceGroupId,
            configuration.Id,
            configuration.SourceRepositoryId,
            service.Id,
            "main",
            "abc123",
            new SourceBuildInputVersion(1, 1, 1),
            configuration.Recipe,
            Data.UserId,
            Data.UserEmail,
            new SourceBuildJobFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow));
        await Fixture.DbContext.SourceBuildJobs.InsertOneAsync(job);
        return new Seeded(resourceGroupId, service.Id, configuration.Id, job.Id);
    }

    private IReadOnlyList<Seeded> In(params string[] groups) =>
        seeded.Where(item => groups.Contains(item.GroupId)).ToArray();

    private static IEnumerable<string> ReadRoutes(Seeded item) =>
    [
        $"{Jobs}/{item.JobId}",
        $"{Jobs}/{item.JobId}/logs?webServiceId={item.WebServiceId}",
    ];

    private static IEnumerable<GuardedAction> Actions(Seeded item) =>
    [
        new(
            "update configuration",
            "PUT",
            $"{Configurations}/{item.ConfigurationId}",
            SourceBuildsPermissions.Write,
            TenantRole.Member,
            new { recipe = new { dockerfile = "FROM busybox" }, expectedRevision = StaleRevision }),
        new(
            "start build",
            "POST",
            $"{Configurations}/{item.ConfigurationId}/builds",
            SourceBuildsPermissions.Write,
            TenantRole.Member),
        new(
            "delete configuration",
            "DELETE",
            $"{Configurations}/{item.ConfigurationId}",
            SourceBuildsPermissions.Delete,
            TenantRole.Member),
    ];

    private static object CreateBody(string webServiceId) => new
    {
        technicalName = "scoped-" + ObjectId.GenerateNewId().ToString()[^8..],
        sourceRepositoryId = ObjectId.GenerateNewId().ToString(),
        webServiceId,
        recipe = new { dockerfile = "FROM scratch" },
    };

    private async Task<string> StoredStateAsync(Seeded item)
    {
        var configuration = await Fixture.DbContext
            .SourceBuildConfigurations
            .Find(row => row.Id == item.ConfigurationId)
            .SingleOrDefaultAsync();
        var jobs = await Fixture.DbContext.SourceBuildJobs.CountDocumentsAsync(row =>
            row.TenantId == Data.TenantId && row.ConfigurationId == item.ConfigurationId);
        return $"configuration={configuration?.Revision}/{configuration?.Recipe.Dockerfile};jobs={jobs}";
    }

    private async Task<IReadOnlyList<string>> ConfigurationIdsAsync()
    {
        using var response = await Client.GetAsync(Configurations);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{Configurations}: {body}");
        using var document = JsonDocument.Parse(body);
        return document.RootElement.EnumerateArray().Select(item => item.GetProperty("id").GetString()!).ToArray();
    }

    /// <summary>Reads every job page, asserting that each page and its total agree with <paramref name="expectedTotal" />.</summary>
    private async Task<IReadOnlyList<string>> JobIdsAsync(int expectedTotal)
    {
        var seen = new List<string>();
        var pages = (expectedTotal + PageSize - 1) / PageSize;
        for (var pageNumber = 1; pageNumber <= pages + 1; pageNumber++)
        {
            var route = $"{Jobs}?pageNumber={pageNumber}&pageSize={PageSize}";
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

    private async Task<string> AssertNotFoundAsync(
        HttpMethod method,
        string route,
        object? body)
    {
        using var response = await SendAsync(method, route, body);
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == HttpStatusCode.NotFound,
            $"{method} {route}: {response.StatusCode} {content}");
        return content;
    }

    private async Task AssertForbiddenAsync(GuardedAction action)
    {
        using var response = await SendAsync(new HttpMethod(action.Method), action.Route, action.Body);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{action}: {response.StatusCode} {body}");
        Assert.Contains(PermissionRequired, body);
        Assert.Contains(action.Permission, body);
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

    private sealed record Seeded(
        string GroupId,
        string WebServiceId,
        string ConfigurationId,
        string JobId
    );
}
