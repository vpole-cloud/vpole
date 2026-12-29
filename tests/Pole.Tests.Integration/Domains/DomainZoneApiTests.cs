// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Dns;
using Pole.Features.Audit.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Domains.Application;
using Pole.Features.Domains.Application.Endpoints;
using Pole.Features.Domains.Contracts;
using Pole.Features.Domains.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Domains;

[Collection(IntegrationTestCollection.Global2)]
public sealed class DomainZoneApiTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture)
{
    private readonly string OtherTenantId = ObjectId.GenerateNewId().ToString();

    [Fact]
    public async Task Binding_usage_is_paged_tenant_scoped_and_resolves_exact_owner_and_pending_target_for_viewer()
    {
        var zone = await CreateZoneAsync("owners");
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("domain-owners"));
        using var create = await Client.PostAsJsonAsync(
            "/api/v1/web-services",
            Data.CreateWebServiceRequest(group.Name).Body);
        Assert.Equal(HttpStatusCode.Accepted, create.StatusCode);
        var service = (await create.Content.ReadFromJsonAsync<CreateWebServiceResponse>())!;
        var placement = service.Placement;
        foreach (var label in new[] { "alpha", "beta" })
        {
            using var attach = await Client.PostAsJsonAsync(
                "/api/v1/web-services/web-api/hostnames",
                new { tenantDomainZoneId = zone.Id, relativeName = label, technicalName = label });
            Assert.Equal(HttpStatusCode.Accepted, attach.StatusCode);
        }

        await InsertBindingAsync(OtherTenantId, zone, "foreign-canary");
        await SetCurrentUserRoleAsync(TenantRole.Viewer);

        using var first = await Client.GetAsync($"/api/v1/domain-zones/{zone.Id}/bindings?pageNumber=1&pageSize=1");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var page = (await first.Content.ReadFromJsonAsync<GetDomainZoneBindingsResponse>())!;
        Assert.Equal(2, page.TotalCount);
        var owner = Assert.Single(page.Items);
        Assert.Equal("alpha." + zone.Domain, owner.Binding.Hostname);
        Assert.Equal("web-api", owner.ResourceDisplayName);
        Assert.Equal(group.Id, owner.ResourceGroupId);
        Assert.Equal(placement.DeploymentId, owner.Placement!.DeploymentId);
        Assert.DoesNotContain(TestData.DefaultDeploymentTargetId, await first.Content.ReadAsStringAsync());
        Assert.Equal(ResourceDeploymentStatus.WaitingForRuntimeCell, owner.Placement.Status);
        Assert.DoesNotContain("foreign-canary", await first.Content.ReadAsStringAsync());
        using var second = await Client.GetAsync($"/api/v1/domain-zones/{zone.Id}/bindings?pageNumber=2&pageSize=1");
        var next = (await second.Content.ReadFromJsonAsync<GetDomainZoneBindingsResponse>())!;
        Assert.Equal("beta." + zone.Domain, Assert.Single(next.Items).Binding.Hostname);
    }

    [Fact]
    public async Task List_counts_the_same_addresses_that_the_page_of_each_zone_lists()
    {
        var used = await CreateZoneAsync("counted");
        var single = await CreateZoneAsync("single");
        var unused = await CreateZoneAsync("unused");
        await InsertBindingAsync(Data.TenantId, used, "alpha");
        await InsertBindingAsync(Data.TenantId, used, "beta");
        await InsertBindingAsync(Data.TenantId, single, "alpha");
        // Neither read may show that somebody else has a hostname in the zone.
        await InsertBindingAsync(OtherTenantId, used, "foreign");
        await InsertBindingAsync(OtherTenantId, unused, "foreign");
        await SetCurrentUserRoleAsync(TenantRole.Viewer);

        using var response = await Client.GetAsync("/api/v1/domain-zones/");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var zones = (await response.Content.ReadFromJsonAsync<IReadOnlyList<DomainZoneListItemDto>>())!;
        Assert.Equal(
            [("counted", 2L), ("single", 1L), ("unused", 0L)],
            zones.Select(zone => (zone.Label, zone.AddressCount)));
        foreach (var zone in zones)
        {
            using var page = await Client.GetAsync($"/api/v1/domain-zones/{zone.Id}/bindings");
            var addresses = (await page.Content.ReadFromJsonAsync<GetDomainZoneBindingsResponse>())!;
            Assert.Equal(addresses.TotalCount, zone.AddressCount);
        }
    }

    [Fact]
    public async Task Binding_usage_hides_foreign_zones_and_bounds_page_size()
    {
        var zone = await CreateZoneAsync("usage-bounds");
        using var invalid = await Client.GetAsync($"/api/v1/domain-zones/{zone.Id}/bindings?pageNumber=1&pageSize=101");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        await Fixture.Database
            .GetCollection<TenantDomainZone>("TenantDomainZones")
            .UpdateOneAsync(
                item => item.Id == zone.Id,
                Builders<TenantDomainZone>.Update.Set(item => item.TenantId, OtherTenantId));
        using var hidden = await Client.GetAsync($"/api/v1/domain-zones/{zone.Id}/bindings");
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        Assert.DoesNotContain(zone.Domain, await hidden.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task GetById_ReturnsTenantZoneThroughTypedOutcome()
    {
        using var created = await CreateAsync("company");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var createdZone = await created.Content.ReadFromJsonAsync<DomainZoneDto>();
        Assert.NotNull(createdZone);

        using var response = await Client.GetAsync($"/api/v1/domain-zones/{createdZone.Id}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var zone = await response.Content.ReadFromJsonAsync<DomainZoneDto>();
        Assert.NotNull(zone);
        Assert.Equal(createdZone.Id, zone.Id);
        Assert.Equal(createdZone.TenantId, zone.TenantId);
        Assert.Equal(createdZone.Domain, zone.Domain);
        Assert.Equal(createdZone.Revision, zone.Revision);
    }

    [Fact]
    public async Task GetById_ReturnsNotFoundWithoutLeakingAnotherTenantZone()
    {
        var foreignZone = TenantDomainZoneFactory.CreateManagedReservation(
            OtherTenantId,
            TestData.DefaultDeploymentTargetId,
            "foreign",
            DnsName.Create("apps.test.local"),
            "zone-" + ObjectId.GenerateNewId(),
            new TenantDomainZoneFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow));
        await Fixture.Database.GetCollection<TenantDomainZone>("TenantDomainZones").InsertOneAsync(foreignZone);

        using var response = await Client.GetAsync($"/api/v1/domain-zones/{foreignZone.Id}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(
            "tag:vpole.cloud,2026:problem:domains.zone.not-found",
            problem.RootElement.GetProperty("type").GetString());
        Assert.Equal("domains.zone.not-found", problem.RootElement.GetProperty("code").GetString());
        Assert.Equal(foreignZone.Id, problem.RootElement.GetProperty("domainZoneId").GetString());
        Assert.Equal((int)HttpStatusCode.NotFound, problem.RootElement.GetProperty("status").GetInt32());
    }

    [Fact]
    public async Task GetAll_ReturnsTenantZonesThroughOutcomeHandler()
    {
        using var created = await CreateAsync("company");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        using var response = await Client.GetAsync("/api/v1/domain-zones/");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var zones = await response.Content.ReadFromJsonAsync<IReadOnlyList<TenantDomainZoneSnapshot>>();
        Assert.NotNull(zones);
        var zone = Assert.Single(zones);
        Assert.Equal(Data.TenantId, zone.TenantId);
        Assert.Equal("company.apps.test.local", zone.Domain);
    }

    [Fact]
    public async Task Delete_ReturnsNoContentAndCommitsDeletion()
    {
        var zone = await CreateZoneAsync("delete-success");

        using var response = await DeleteAsync(zone.Id);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.False(await ZoneExistsAsync(zone.Id));
    }

    [Fact]
    public async Task Delete_RejectsGeneratedZoneAndKeepsIt()
    {
        var zone = TenantDomainZoneFactory.CreateGenerated(
            Data.TenantId,
            TestData.DefaultDeploymentTargetId,
            $"{TenantDomainZoneLabelPolicy.GeneratedPrefix}delete",
            DnsName.Create("apps.test.local"),
            new TenantDomainZoneFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow));
        await Fixture.Database.GetCollection<TenantDomainZone>("TenantDomainZones").InsertOneAsync(zone);

        using var response = await DeleteAsync(zone.Id);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await AssertDomainProblemAsync(
            response,
            "tag:vpole.cloud,2026:problem:domains.zone.delete.generated",
            "domains.zone.delete.generated",
            problem => Assert.Equal(zone.Id, problem.GetProperty("domainZoneId").GetString()));
        Assert.True(await ZoneExistsAsync(zone.Id));
    }

    [Fact]
    public async Task Delete_RejectsZoneWithHostnameBindingsAndKeepsIt()
    {
        var zone = await CreateZoneAsync("delete-bound");
        var binding = HostnameBindingFactory.CreateCustom(
            Data.TenantId,
            zone.Id,
            TestData.DefaultDeploymentTargetId,
            ResourceTypeId.Create("pole/web-service"),
            ObjectId.GenerateNewId().ToString(),
            ObjectId.GenerateNewId().ToString(),
            "api",
            DnsName.Create(zone.Domain),
            "binding-" + ObjectId.GenerateNewId(),
            new HostnameBindingFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow));
        await Fixture.Database.GetCollection<HostnameBinding>("HostnameBindings").InsertOneAsync(binding);

        using var response = await DeleteAsync(zone.Id);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await AssertDomainProblemAsync(
            response,
            "tag:vpole.cloud,2026:problem:domains.zone.delete.has-hostname-bindings",
            "domains.zone.delete.has-hostname-bindings",
            problem =>
            {
                Assert.Equal(zone.Id, problem.GetProperty("domainZoneId").GetString());
                Assert.Equal(1, problem.GetProperty("bindingCount").GetInt64());
            });
        Assert.True(await ZoneExistsAsync(zone.Id));
    }

    [Fact]
    public async Task Delete_AbortsDeletionWhenReferenceRemovalIsRejected()
    {
        var zone = await CreateZoneAsync("delete-reference");
        RejectDeploymentTargetReferenceRemoval();

        using var response = await DeleteAsync(zone.Id);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await AssertDomainProblemAsync(
            response,
            "tag:vpole.cloud,2026:problem:domains.zone.delete.reference-removal-rejected",
            "domains.zone.delete.reference-removal-rejected",
            problem =>
            {
                Assert.Equal(zone.Id, problem.GetProperty("domainZoneId").GetString());
                Assert.False(problem.TryGetProperty("deploymentTargetId", out _));
            });
        Assert.True(await ZoneExistsAsync(zone.Id));
    }

    [Fact]
    public async Task Delete_ReturnsNotFoundWithoutDeletingAnotherTenantZone()
    {
        var foreignZone = TenantDomainZoneFactory.CreateManagedReservation(
            OtherTenantId,
            TestData.DefaultDeploymentTargetId,
            "foreign-delete",
            DnsName.Create("apps.test.local"),
            "zone-" + ObjectId.GenerateNewId(),
            new TenantDomainZoneFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow));
        await Fixture.Database.GetCollection<TenantDomainZone>("TenantDomainZones").InsertOneAsync(foreignZone);

        using var response = await DeleteAsync(foreignZone.Id);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await AssertDomainProblemAsync(
            response,
            "tag:vpole.cloud,2026:problem:domains.zone.not-found",
            "domains.zone.not-found",
            problem => Assert.Equal(foreignZone.Id, problem.GetProperty("domainZoneId").GetString()));
        Assert.True(await ZoneExistsAsync(foreignZone.Id));
    }

    [Fact]
    public async Task Delete_AuthorizationPipelineShortCircuitsWithoutDeleting()
    {
        var zone = await CreateZoneAsync("delete-forbidden");
        await SetCurrentUserRoleAsync(TenantRole.Viewer);

        using var response = await DeleteAsync(zone.Id);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.True(await ZoneExistsAsync(zone.Id));
    }

    [Fact]
    public async Task Create_ReturnsCreatedSnapshotAndCommitsReservation()
    {
        using var response = await CreateAsync("company");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var zone = await response.Content.ReadFromJsonAsync<DomainZoneDto>();
        Assert.NotNull(zone);
        Assert.Equal(Data.TenantId, zone.TenantId);
        Assert.DoesNotContain(TestData.DefaultDeploymentTargetId, await response.Content.ReadAsStringAsync());
        Assert.Equal("company.apps.test.local", zone.Domain);
        Assert.Equal(1L, await ZoneCountAsync());
    }

    [Fact]
    public async Task Create_IgnoresATargetInTheRequest()
    {
        using var response = await Client.PostAsJsonAsync(
            "/api/v1/domain-zones/",
            new
            {
                deploymentTargetId = ObjectId.GenerateNewId().ToString(), label = "company", technicalName = "company"
            });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var zone = await Fixture.Database
            .GetCollection<TenantDomainZone>("TenantDomainZones")
            .Find(item => item.TenantId == Data.TenantId)
            .SingleAsync();
        Assert.Equal(TestData.DefaultDeploymentTargetId, zone.DeploymentTargetId);
    }

    [Fact]
    public async Task Create_ReturnsProviderProblemWithoutWritingWhenTargetRejectsReservations()
    {
        RejectNewDeploymentTargetWorkloads();

        using var response = await CreateAsync("company");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await AssertProblemAsync(
            response,
            "tag:vpole.cloud,2026:problem:deployment-targets.new-workloads-unavailable",
            "deployment-targets.new-workloads-unavailable");
        Assert.Equal(0L, await ZoneCountAsync());
    }

    [Fact]
    public async Task Create_ReturnsDomainProblemAndKeepsFirstReservationOnDuplicate()
    {
        using var first = await CreateAsync("company");
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        using var duplicate = await CreateAsync("company");

        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        using var problem = JsonDocument.Parse(await duplicate.Content.ReadAsStringAsync());
        Assert.Equal(
            "tag:vpole.cloud,2026:problem:domains.zone.already-reserved",
            problem.RootElement.GetProperty("type").GetString());
        Assert.Equal("domains.zone.already-reserved", problem.RootElement.GetProperty("code").GetString());
        Assert.Equal("company.apps.test.local", problem.RootElement.GetProperty("domain").GetString());
        Assert.Equal(1L, await ZoneCountAsync());
    }

    [Fact]
    public async Task Zone_creation_and_deletion_are_recorded_and_rejected_requests_record_nothing()
    {
        var zone = await CreateZoneAsync("audited");
        using var duplicate = await CreateAsync("audited");
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        using var deleted = await DeleteAsync(zone.Id);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var repeated = await DeleteAsync(zone.Id);
        Assert.Equal(HttpStatusCode.NotFound, repeated.StatusCode);

        var records = await Fixture.Database.AuditRecordsForAsync(Data.TenantId, zone.Id);
        Assert.Equal(
            ["pole/domain-zone.created", "pole/domain-zone.deleted"],
            records.Select(record => record.ActionId));
        Assert.All(
            records,
            record => Assert.Equal(new UserAuditActorRecord(Data.UserId, Data.UserEmail), record.Actor));
        Assert.All(
            records,
            record => Assert.Equal(
                [new AuditSubjectRecord("pole/domain-zone", zone.Id, zone.TechnicalName!, null, null)],
                record.Subjects));
        Assert.Equal(
            [
                new AuditChangeRecord("domain", new AuditChangeValuesRecord(null, "audited.apps.test.local")),
                new AuditChangeRecord("label", new AuditChangeValuesRecord(null, "audited")),
            ],
            records[0].Changes);
        Assert.Empty(records[1].Changes);
    }

    [Fact]
    public async Task ValidationPipeline_ShortCircuitsOutcomeHandlerWithoutWriting()
    {
        using var response = await CreateAsync("not valid");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(
            "tag:vpole.cloud,2026:problem:request.validation.failed",
            problem.RootElement.GetProperty("type").GetString());
        Assert.Equal("request.validation.failed", problem.RootElement.GetProperty("code").GetString());
        Assert.Equal((int)HttpStatusCode.BadRequest, problem.RootElement.GetProperty("status").GetInt32());
        var errors = problem.RootElement.GetProperty("errors");
        Assert.True(errors.TryGetProperty("Body.Label", out _));
        Assert.Equal(0L, await ZoneCountAsync());
    }

    [Fact]
    public async Task AuthorizationPipeline_ShortCircuitsOutcomeHandlerWithoutWriting()
    {
        await SetCurrentUserRoleAsync(TenantRole.Viewer);

        using var response = await CreateAsync("company");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(
            "tag:vpole.cloud,2026:problem:tenant.authorization.permission-required",
            problem.RootElement.GetProperty("type").GetString());
        Assert.Equal("tenant.authorization.permission-required", problem.RootElement.GetProperty("code").GetString());
        Assert.Equal((int)HttpStatusCode.Forbidden, problem.RootElement.GetProperty("status").GetInt32());
        Assert.Equal(DomainsPermissions.Write, problem.RootElement.GetProperty("permission").GetString());
        Assert.Equal(0L, await ZoneCountAsync());
    }

    private Task<HttpResponseMessage> CreateAsync(string label) => Client.PostAsJsonAsync(
        "/api/v1/domain-zones/",
        new { label, technicalName = "zone-" + ObjectId.GenerateNewId() });

    private async Task<TenantDomainZoneSnapshot> CreateZoneAsync(string label)
    {
        using var response = await CreateAsync(label);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var zone = await response.Content.ReadFromJsonAsync<TenantDomainZoneSnapshot>();
        Assert.NotNull(zone);
        return zone;
    }

    private Task<HttpResponseMessage> DeleteAsync(string zoneId) =>
        Client.DeleteAsync($"/api/v1/domain-zones/{zoneId}");

    private Task InsertBindingAsync(
        string tenantId,
        TenantDomainZoneSnapshot zone,
        string relativeName) => Fixture.Database
        .GetCollection<HostnameBinding>("HostnameBindings")
        .InsertOneAsync(
            HostnameBindingFactory.CreateCustom(
                tenantId,
                zone.Id,
                TestData.DefaultDeploymentTargetId,
                ResourceTypeId.Create("pole/web-service"),
                ObjectId.GenerateNewId().ToString(),
                ObjectId.GenerateNewId().ToString(),
                relativeName,
                DnsName.Create(zone.Domain),
                "binding-" + ObjectId.GenerateNewId(),
                new HostnameBindingFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow)));

    private async Task<bool> ZoneExistsAsync(string zoneId) => await Fixture.Database
        .GetCollection<TenantDomainZone>("TenantDomainZones")
        .CountDocumentsAsync(zone => zone.Id == zoneId) == 1;

    private Task<long> ZoneCountAsync() => Fixture.Database
        .GetCollection<TenantDomainZone>("TenantDomainZones")
        .CountDocumentsAsync(Builders<TenantDomainZone>.Filter.Empty);

    private static async Task AssertProblemAsync(
        HttpResponseMessage response,
        string type,
        string code)
    {
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(type, problem.RootElement.GetProperty("type").GetString());
        Assert.Equal(code, problem.RootElement.GetProperty("code").GetString());
        Assert.False(problem.RootElement.TryGetProperty("deploymentTargetId", out _));
        Assert.Equal((int)response.StatusCode, problem.RootElement.GetProperty("status").GetInt32());
    }

    private static async Task AssertDomainProblemAsync(
        HttpResponseMessage response,
        string type,
        string code,
        Action<JsonElement>? assertExtensions = null)
    {
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(type, problem.RootElement.GetProperty("type").GetString());
        Assert.Equal(code, problem.RootElement.GetProperty("code").GetString());
        Assert.Equal((int)response.StatusCode, problem.RootElement.GetProperty("status").GetInt32());
        assertExtensions?.Invoke(problem.RootElement);
    }

    private async Task SetCurrentUserRoleAsync(TenantRole role)
    {
        var tenant = await Fixture.DbContext.Tenants.Find(item => item.Id == Data.TenantId).SingleAsync();
        var updated = tenant with
        {
            Members = tenant.Members
                .Select(member => member.UserId == Data.UserId ? member with { Role = role } : member)
                .ToImmutableList(),
        };
        await Fixture.DbContext.Tenants.ReplaceOneAsync(item => item.Id == Data.TenantId, updated);
    }
}
