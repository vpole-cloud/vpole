// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.SourceBuilds.Application;
using Pole.Features.SourceBuilds.Domain;
using Pole.Features.WebServices.Application.Changes;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Domain;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.WebServices;

/// <summary>The one list of what happened to a WebService: its builds, their releases and releases without a build.</summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed class WebServiceChangesApiTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private static readonly DateTime Start = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private readonly TestResourceGroupAccess groupAccess = new();
    private bool mayReadBuilds = true;
    private ResourceGroup group = null!;
    private WebService service = null!;

    protected override void ConfigureTestServices(IServiceCollection services)
    {
        groupAccess.ReplaceIn(services);
        services.Replace(
            ServiceDescriptor.Scoped<ITenantPermissionEvaluator>(provider => new Evaluator(
                ActivatorUtilities.CreateInstance<TenantPermissionEvaluator>(provider),
                () => mayReadBuilds)));
    }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("changes"));
        service = await Fixture.DbContext.InsertWebServiceAsync(
            Data.SeedWebService(group.Id, id: ObjectId.GenerateNewId().ToString(), activeRevision: 3));
    }

    [Fact]
    public async Task A_build_and_its_release_are_one_change_and_pages_give_each_change_once()
    {
        var delivered = await InsertBuildAsync(0, "Add the header");
        var failed = await InsertBuildAsync(
            2,
            "Break the build",
            job => job.StartCloning(Start.AddMinutes(2))
                .Fail(SourceBuildPhase.Cloning, "CloneFailed", "The branch is gone.", Start.AddMinutes(3)));
        var first = await InsertReleaseAsync(1, 1, delivered);
        var second = await InsertReleaseAsync(2, 4);
        var waiting = await InsertBuildAsync(5, null);
        var third = await InsertReleaseAsync(3, 6);

        var ids = new List<string>();
        var after = "";
        var pages = 0;
        do
        {
            var page = await GetAsync($"changes?pageSize=2{after}");
            Assert.True(page.BuildsIncluded);
            Assert.True(page.Items.Length <= 2);
            ids.AddRange(page.Items.Select(item => item.Id));
            after = page.NextCursor is { } cursor ? $"&after={Uri.EscapeDataString(cursor)}" : "";
        } while (after.Length > 0 && ++pages < 10);

        Assert.Equal([third.Id, waiting.Id, second.Id, failed.Id, delivered.Id], ids);
        var all = (await GetAsync("changes")).Items;
        Assert.Equal([true, false, false, false, false], all.Select(item => item.Release?.IsCurrent ?? false));
        Assert.Equal(first.Id, all[4].Release!.Id);
        Assert.Equal("Add the header", all[4].Commit!.Title);
        Assert.Equal(delivered.Id, all[4].Build!.Id);
        Assert.Equal(WebServiceChangeStep.Build, all[3].StoppedAt);
        Assert.Equal(new WebServiceChangeFailureDto("CloneFailed", "The branch is gone."), all[3].Failure);
        Assert.Equal("Cloning", all[3].Build!.Phase);
        Assert.Equal(Start.AddMinutes(3), all[3].Build!.FinishedAtUtc);
        Assert.Null(all[4].Release!.Changes);
    }

    [Fact]
    public async Task One_change_is_found_by_its_build_its_release_and_as_the_current_one()
    {
        var delivered = await InsertBuildAsync(0, "Add the header");
        var release = await InsertReleaseAsync(1, 1, delivered);
        var newer = await InsertBuildAsync(5, "Not ready");

        foreach (var id in new[] { delivered.Id, release.Id, "current" })
        {
            var details = await GetDetailsAsync(id);
            Assert.Equal(delivered.Id, details.Change.Id);
            Assert.True(details.Change.Release!.IsCurrent);
            Assert.Equal("Add the header", details.Change.Commit!.Title);
            Assert.NotNull(details.PortCount);
        }

        var building = await GetDetailsAsync(newer.Id);
        Assert.Null(building.Change.Release);
        Assert.Null(building.PortCount);
        foreach (var missing in new[] { ObjectId.GenerateNewId().ToString(), "something" })
        {
            using var response = await Client.GetAsync($"/api/v1/web-services/{service.Id}/changes/{missing}");
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Contains("web-services.change-not-found", await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task Changes_of_another_service_tenant_or_hidden_group_are_not_found()
    {
        var build = await InsertBuildAsync(0, "Mine");
        var other = await Fixture.DbContext.InsertWebServiceAsync(
            Data.SeedWebService(group.Id, name: "other", id: ObjectId.GenerateNewId().ToString()));
        var foreign = await Fixture.DbContext.InsertWebServiceAsync(
            Data.SeedWebService(
                group.Id,
                ObjectId.GenerateNewId().ToString(),
                "foreign",
                ObjectId.GenerateNewId().ToString()));

        Assert.Empty((await GetAsync("changes", other.Id)).Items);
        await AssertNotFoundAsync($"{other.Id}/changes/{build.Id}");
        await AssertNotFoundAsync($"{foreign.Id}/changes");
        groupAccess.Select(Data.TenantId, ObjectId.GenerateNewId().ToString());
        await AssertNotFoundAsync($"{service.Id}/changes");
        await AssertNotFoundAsync($"{service.Id}/changes/{build.Id}");
        await AssertNotFoundAsync($"{service.Id}/changes/current");
    }

    [Fact]
    public async Task A_caller_who_may_not_read_builds_sees_releases_without_them()
    {
        var delivered = await InsertBuildAsync(0, "Hidden title");
        await InsertReleaseAsync(1, 1, delivered);
        var waiting = await InsertBuildAsync(2, "Hidden title");
        mayReadBuilds = false;

        var page = await GetAsync("changes");

        Assert.False(page.BuildsIncluded);
        var change = Assert.Single(page.Items);
        Assert.Equal(delivered.Id, change.Id);
        Assert.Null(change.Build);
        Assert.Equal(new WebServiceChangeCommitDto(delivered.CommitSha, null), change.Commit);
        var details = await GetDetailsAsync(delivered.Id);
        Assert.False(details.BuildsIncluded);
        Assert.Null(details.Change.Commit!.Title);
        await AssertNotFoundAsync($"{service.Id}/changes/{waiting.Id}");
    }

    [Fact]
    public async Task Rollback_is_available_exactly_when_the_command_accepts_it()
    {
        using var create = await Client.PostAsJsonAsync(
            "/api/v1/web-services",
            Data.CreateWebServiceRequest(group.Id, "rolled-back").Body);
        Assert.Equal(HttpStatusCode.Accepted, create.StatusCode);
        var id = (await create.Content.ReadFromJsonAsync<CreateWebServiceResponse>())!.WebServiceId;
        using var redeploy = await Client.PostAsync(
            "/api/v1/web-services/rolled-back/redeploy?expectedRevision=1",
            null);
        Assert.Equal(HttpStatusCode.Accepted, redeploy.StatusCode);
        await Fixture.Database
            .WebServiceReleases()
            .UpdateOneAsync(
                item => item.WebServiceId == id && item.ResourceRevision == 1,
                Builders<WebServiceRelease>.Update.Set(item => item.Outcome, WebServiceReleaseOutcome.Succeeded));
        var inventory = Fixture.Database.GetCollection<ManagedDeclaration>("ManagedDeclarations");
        var owner = new ManagedDeclaration(
            $"{Data.TenantId}/WebService/rolled-back",
            Data.TenantId,
            "WebService",
            "rolled-back",
            ObjectId.GenerateNewId().ToString(),
            "https://example.test/repository",
            id,
            "hash",
            "hash",
            null,
            false,
            ObjectId.GenerateNewId().ToString(),
            "Completed",
            0,
            GitResourceMaterialization.Created,
            GitManagedProjectionsFactory.Empty());

        await inventory.InsertOneAsync(owner);
        Assert.Equal(WebServiceRollbackAvailability.ManagedByGit, await AvailabilityAsync());
        using (var refused = await RollbackAsync())
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Contains("web-services.git-owned", await refused.Content.ReadAsStringAsync());
        }

        await inventory.DeleteOneAsync(item => item.Id == owner.Id);
        Assert.Equal(WebServiceRollbackAvailability.Available, await AvailabilityAsync());
        using var accepted = await RollbackAsync();
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);

        async Task<WebServiceRollbackAvailability> AvailabilityAsync()
        {
            var listed = (await GetAsync("changes", id)).Items.Single(item => item.Release!.Revision == 1);
            var details = await GetDetailsAsync(listed.Id, id);
            Assert.Equal(listed.Release!.Rollback, details.Change.Release!.Rollback);
            return listed.Release.Rollback;
        }

        Task<HttpResponseMessage> RollbackAsync() => Client.PostAsJsonAsync(
            "/api/v1/web-services/rolled-back/rollback",
            new { targetRevision = 1, expectedRevision = 2 });
    }

    [Theory]
    [InlineData("pageSize=0")]
    [InlineData("pageSize=51")]
    [InlineData("after=foreign")]
    public async Task Invalid_pages_are_refused(string query)
    {
        using var response = await Client.GetAsync($"/api/v1/web-services/{service.Id}/changes?{query}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private async Task<WebServiceChangePageDto> GetAsync(string path, string? serviceId = null)
    {
        using var response = await Client.GetAsync($"/api/v1/web-services/{serviceId ?? service.Id}/{path}");
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonSerializer.Deserialize<WebServiceChangePageDto>(body, JsonSerializerOptions.Web)!;
    }

    private async Task<WebServiceChangeDetailsDto> GetDetailsAsync(string id, string? serviceId = null)
    {
        using var response = await Client.GetAsync($"/api/v1/web-services/{serviceId ?? service.Id}/changes/{id}");
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonSerializer.Deserialize<WebServiceChangeDetailsDto>(body, JsonSerializerOptions.Web)!;
    }

    private async Task AssertNotFoundAsync(string path)
    {
        using var response = await Client.GetAsync($"/api/v1/web-services/{path}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private async Task<SourceBuildJob> InsertBuildAsync(
        int minute,
        string? title,
        Func<SourceBuildJob, SourceBuildJob>? advance = null)
    {
        var job = SourceBuildJobFactory.CreateManual(
            Data.TenantId,
            group.Id,
            ObjectId.GenerateNewId().ToString(),
            ObjectId.GenerateNewId().ToString(),
            service.Id,
            "main",
            "abc123",
            new SourceBuildInputVersion(1, 1, 1),
            new SourceBuildRecipe("FROM scratch"),
            Data.UserId,
            Data.UserEmail,
            new SourceBuildJobFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), Start.AddMinutes(minute)),
            title);
        job = advance?.Invoke(job) ?? job;
        await Fixture.DbContext.SourceBuildJobs.InsertOneAsync(job);
        return job;
    }

    private async Task<WebServiceRelease> InsertReleaseAsync(
        long revision,
        int minute,
        SourceBuildJob? build = null)
    {
        var release = WebServiceReleaseFactory.CreatePending(
            Data.TenantId,
            service.Id,
            revision,
            build is null ? WebServiceReleaseAction.Update : WebServiceReleaseAction.SourceBuild,
            Data.UserId,
            Data.UserEmail,
            service.Spec,
            new WebServiceReleaseDeployment(
                ObjectId.GenerateNewId().ToString(),
                ObjectId.GenerateNewId().ToString(),
                revision,
                1,
                WebServiceReleaseDeploymentOutcome.Pending,
                null,
                null,
                null),
            null,
            null,
            new WebServiceReleaseFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), Start.AddMinutes(minute)),
            service.Exposure,
            build is null
                ? null
                : new SourceBuildReleaseProvenance(
                    build.Id,
                    build.SourceRepositoryId,
                    build.CommitSha,
                    "sha256:digest",
                    null,
                    "registry/app:1"));
        await Fixture.Database.WebServiceReleases().InsertOneAsync(release);
        return release;
    }

    /// <summary>Every built-in role reads builds, so a role without that permission is only possible here.</summary>
    private sealed class Evaluator(
        ITenantPermissionEvaluator production,
        Func<bool> mayReadBuilds
    ) : ITenantPermissionEvaluator
    {
        public TenantReadScope ReadScope => production.ReadScope;

        public bool Has(string permissionId) => production.Has(permissionId);

        public bool Has(string permissionId, string resourceGroupId) =>
            (permissionId != SourceBuildsPermissions.Read || mayReadBuilds()) &&
            production.Has(permissionId, resourceGroupId);

        public TenantReadScope ReadScopeFor(string permissionId) => production.ReadScopeFor(permissionId);

        public TenantReadScope ReadScopeFor(ITenantReadScopedOperation operation) => production.ReadScopeFor(operation);
    }
}
