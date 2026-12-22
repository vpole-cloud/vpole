// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Audit.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.PrivateAccess.Application.Endpoints;
using Pole.Features.PrivateAccess.Domain;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.Tenants.Domain;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceDeployments;
using Pole.Workloads;
using Xunit;

namespace Pole.Tests.Integration.PrivateAccess;

[Collection(IntegrationTestCollection.Tenant4)]
public sealed class PrivateAccessGrantApiTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    [Fact]
    public async Task ResourceNameLookup_ReturnsOnlyOwnActiveGrantForExactTenantResource()
    {
        await SetViewerAsync();
        var otherTenantId = ObjectId.GenerateNewId().ToString();
        var ownResource = RedisFactory.Create(
            Data.TenantId,
            "orders",
            ObjectId.GenerateNewId().ToString(),
            new RedisSpec(new Storage(1, TestData.DefaultStorageProfileId)),
            RedisFactory.DefaultCreateOptions);
        var otherResource = RedisFactory.Create(
            otherTenantId,
            "orders",
            ObjectId.GenerateNewId().ToString(),
            new RedisSpec(new Storage(1, TestData.DefaultStorageProfileId)),
            RedisFactory.DefaultCreateOptions);
        await Fixture.Database.GetCollection<Redis>("RedisServices").InsertManyAsync([ownResource, otherResource]);

        var deploymentId = ObjectId.GenerateNewId().ToString();
        await Fixture.DbContext.ResourceDeployments.InsertOneAsync(AppliedDeployment(ownResource.Id, deploymentId));

        var own = PrivateAccessGrantFactory.Create(
            Data.TenantId,
            ownResource.ResourceGroupId,
            Data.UserId,
            "pole/redis",
            ownResource.Id,
            deploymentId,
            "redis",
            Data.UserId,
            DateTime.UtcNow,
            DateTime.UtcNow.AddHours(1));
        var anotherTenant = PrivateAccessGrantFactory.Create(
            otherTenantId,
            otherResource.ResourceGroupId,
            Data.UserId,
            "pole/redis",
            otherResource.Id,
            ObjectId.GenerateNewId().ToString(),
            "redis",
            Data.UserId,
            DateTime.UtcNow,
            DateTime.UtcNow.AddHours(1));
        var anotherSubject = own with
        {
            Id = ObjectId.GenerateNewId().ToString(),
            SubjectUserId = "someone-else",
        };
        await Fixture.Database
            .GetCollection<PrivateAccessGrant>("PrivateAccessGrants")
            .InsertManyAsync([own, anotherTenant, anotherSubject]);

        var response = await Client.GetAsync("/api/v1/private-access/resources/redis/grants?name=orders");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var options = await response.Content.ReadFromJsonAsync<PrivateAccessResourceGrantOptions>();
        Assert.Equal(own.Id, Assert.Single(Assert.IsType<PrivateAccessResourceGrantOptions>(options).Items).GrantId);

        using var nameWithSlash = await Client.GetAsync(
            "/api/v1/private-access/resources/redis/grants?name=orders%2F2026");
        Assert.Equal(HttpStatusCode.OK, nameWithSlash.StatusCode);
    }

    [Fact]
    public async Task ResourceNameLookup_ExcludesStaleDeploymentAndRemovedEndpoint()
    {
        await SetViewerAsync();
        var resource = RedisFactory.Create(
            Data.TenantId,
            "orders",
            ObjectId.GenerateNewId().ToString(),
            new RedisSpec(new Storage(1, TestData.DefaultStorageProfileId)),
            RedisFactory.DefaultCreateOptions);
        await Fixture.Database.GetCollection<Redis>("RedisServices").InsertOneAsync(resource);

        var deploymentId = ObjectId.GenerateNewId().ToString();
        var applied = AppliedDeployment(resource.Id, deploymentId);
        await Fixture.DbContext.ResourceDeployments.InsertOneAsync(applied);

        var missingDeployment = GrantForResource(resource.Id, ObjectId.GenerateNewId().ToString(), "redis");
        var removedEndpoint = GrantForResource(resource.Id, deploymentId, "removed");
        await Fixture.Database
            .GetCollection<PrivateAccessGrant>("PrivateAccessGrants")
            .InsertManyAsync([missingDeployment, removedEndpoint]);

        var unavailable = await GetResourceGrantOptionsAsync();
        Assert.Empty(unavailable.Items);

        var available = GrantForResource(resource.Id, deploymentId, "redis");
        await Fixture.Database.GetCollection<PrivateAccessGrant>("PrivateAccessGrants").InsertOneAsync(available);
        var current = await GetResourceGrantOptionsAsync();
        Assert.Equal(available.Id, Assert.Single(current.Items).GrantId);

        // The periodic verification of the applied generation keeps the grant usable.
        var verifying = applied with
        {
            State = new PendingResourceDeploymentState(
                applied.DesiredGeneration,
                ResourceDeploymentOperation.Apply,
                AttemptCount: 0,
                DateTime.UtcNow),
        };
        await Fixture.DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == deploymentId, verifying);
        Assert.Equal(available.Id, Assert.Single((await GetResourceGrantOptionsAsync()).Items).GrantId);

        // A newer generation that is not applied yet does not.
        var pending = applied with
        {
            DesiredGeneration = applied.DesiredGeneration + 1,
            State = new PendingResourceDeploymentState(
                applied.DesiredGeneration + 1,
                ResourceDeploymentOperation.Apply,
                AttemptCount: 0,
                DateTime.UtcNow),
        };
        await Fixture.DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == deploymentId, pending);
        var noLongerApplied = await GetResourceGrantOptionsAsync();
        Assert.Empty(noLongerApplied.Items);
    }

    [Fact]
    public async Task Viewer_ListsOnlyOwnTenantGrants_AndCannotManageEvenWithPlatformAdminClaim()
    {
        await SetViewerAsync();
        var own = Grant(Data.TenantId, Data.UserId);
        await Fixture.Database
            .GetCollection<PrivateAccessGrant>("PrivateAccessGrants")
            .InsertManyAsync(
            [
                own,
                Grant(Data.TenantId, "someone-else"),
                Grant(ObjectId.GenerateNewId().ToString(), Data.UserId),
            ]);

        var response = await Client.GetAsync("/api/v1/private-access/grants");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var grants = await response.Content.ReadFromJsonAsync<PrivateAccessGrantDto[]>();
        Assert.Equal(own.Id, Assert.Single(Assert.IsType<PrivateAccessGrantDto[]>(grants)).Id);

        var forbidden = await Client.GetAsync("/api/v1/private-access/grants/manage");
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");
        var platformAdmin = await Client.GetAsync("/api/v1/private-access/grants/manage");
        Assert.Equal(HttpStatusCode.Forbidden, platformAdmin.StatusCode);
    }

    [Fact]
    public async Task Another_members_grant_is_visible_only_with_grant_management()
    {
        var other = Grant(Data.TenantId, "someone-else");
        await Fixture.Database.GetCollection<PrivateAccessGrant>("PrivateAccessGrants").InsertOneAsync(other);

        await SetRoleAsync(TenantRole.Member);
        using var member = await Client.GetAsync($"/api/v1/private-access/grants/{other.Id}");
        Assert.Equal(HttpStatusCode.NotFound, member.StatusCode);
        Assert.Contains("private-access.grant-missing", await member.Content.ReadAsStringAsync());

        await SetRoleAsync(TenantRole.Admin);
        using var admin = await Client.GetAsync($"/api/v1/private-access/grants/{other.Id}");
        Assert.Equal(HttpStatusCode.OK, admin.StatusCode);
        Assert.Equal(other.Id, (await admin.Content.ReadFromJsonAsync<PrivateAccessGrantDto>())!.Id);
    }

    [Fact]
    public async Task Grant_management_lists_one_members_grants_with_their_group_and_resource_name()
    {
        var named = Grant(Data.TenantId, "member-a");
        var unregistered = Grant(Data.TenantId, "member-a");
        await Fixture.Database.GetCollection<PrivateAccessGrant>("PrivateAccessGrants").InsertManyAsync(
        [
            named,
            unregistered,
            Grant(Data.TenantId, "member-b"),
            Grant(ObjectId.GenerateNewId().ToString(), "member-a"),
        ]);
        await Fixture.DbContext.ResourceRegistrations.InsertManyAsync(
        [
            ResourceRegistrationFactory.Create(
                Data.TenantId,
                named.ResourceGroupId,
                ResourceTypeId.Create(named.ResourceType),
                named.ResourceId,
                "orders-cache",
                owningPluginId: null,
                new ResourceRegistrationFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow)),
            // The same resource ID registered in another tenant lends no name.
            ResourceRegistrationFactory.Create(
                ObjectId.GenerateNewId().ToString(),
                unregistered.ResourceGroupId,
                ResourceTypeId.Create(unregistered.ResourceType),
                unregistered.ResourceId,
                "foreign",
                owningPluginId: null,
                new ResourceRegistrationFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow)),
        ]);

        using var response = await Client.GetAsync("/api/v1/private-access/grants/manage?subjectUserId=member-a");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var grants = (await response.Content.ReadFromJsonAsync<ManagedPrivateAccessGrantDto[]>())!
            .OrderBy(item => item.ResourceName is null)
            .ToArray();
        Assert.Equal([named.Id, unregistered.Id], grants.Select(item => item.Id));
        Assert.Equal([named.ResourceGroupId, unregistered.ResourceGroupId], grants.Select(item => item.ResourceGroupId));
        Assert.Equal(["orders-cache", null], grants.Select(item => item.ResourceName));
        using var all = await Client.GetAsync("/api/v1/private-access/grants/manage");
        Assert.Equal(3, (await all.Content.ReadFromJsonAsync<ManagedPrivateAccessGrantDto[]>())!.Length);
    }

    [Fact]
    public async Task SessionIssue_RejectsAnotherSubjectsGrant_ThroughRealTenantPipeline()
    {
        await SetViewerAsync();
        var other = Grant(Data.TenantId, "someone-else");
        await Fixture.Database.GetCollection<PrivateAccessGrant>("PrivateAccessGrants").InsertOneAsync(other);

        var response = await Client.PostAsync($"/api/v1/private-access/grants/{other.Id}/sessions", null);

        // The answer matches a missing grant; only the session audit records that another member tried to use it.
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Contains("private-access.grant-unavailable", await response.Content.ReadAsStringAsync());
        var denied = await Fixture.Database.GetCollection<PrivateAccessAudit>("PrivateAccessAudit")
            .Find(item => item.GrantId == other.Id)
            .SingleAsync();
        Assert.Equal(
            PrivateAccessAuditReason.SubjectMismatch,
            Assert.IsType<PrivateAccessSessionIssueDeniedAudit>(denied.State).Reason);
    }

    [Fact]
    public async Task Revoke_records_once_and_names_an_unregistered_resource_by_its_id_in_the_grant_group()
    {
        var grant = Grant(Data.TenantId, "someone-else");
        await Fixture.Database.GetCollection<PrivateAccessGrant>("PrivateAccessGrants").InsertOneAsync(grant);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var response = await Client.DeleteAsync($"/api/v1/private-access/grants/{grant.Id}");
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }

        var record = Assert.Single(await Fixture.Database.AuditRecordsForAsync(Data.TenantId, grant.Id));
        Assert.Equal("pole/private-access-grant.revoked", record.ActionId);
        Assert.Equal(AuditRecordVisibility.Administrators, record.Visibility);
        Assert.Equal(new UserAuditActorRecord(Data.UserId, Data.UserEmail), record.Actor);
        Assert.Equal(
            [
                new AuditSubjectRecord("pole/redis", grant.ResourceId, grant.ResourceId, grant.ResourceGroupId, null),
                new AuditSubjectRecord("pole/private-access-grant", grant.Id, "redis", grant.ResourceGroupId, null),
            ],
            record.Subjects);
        Assert.Equal(
            [
                new AuditChangeRecord("user", new AuditChangeValuesRecord("someone-else", null)),
                new AuditChangeRecord("endpoint", new AuditChangeValuesRecord("redis", null)),
            ],
            record.Changes);
        Assert.Equal(
            0,
            await Fixture.Database
                .GetCollection<PrivateAccessAudit>("PrivateAccessAudit")
                .CountDocumentsAsync(Builders<PrivateAccessAudit>.Filter.Empty));
    }

    private Task SetViewerAsync() => SetRoleAsync(TenantRole.Viewer);

    private Task SetRoleAsync(TenantRole role)
    {
        var filter = Builders<Tenant>.Filter.Eq(item => item.Id, Data.TenantId);
        var members = ImmutableList.Create(
            TenantFactory.CreateMember(Data.TenantId, Data.UserId, Data.UserEmail, role));
        return Fixture.DbContext.Tenants.UpdateOneAsync(
            filter,
            Builders<Tenant>.Update.Set(item => item.Members, members));
    }

    private async Task<PrivateAccessResourceGrantOptions> GetResourceGrantOptionsAsync()
    {
        using var response = await Client.GetAsync("/api/v1/private-access/resources/redis/grants?name=orders");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Assert.IsType<PrivateAccessResourceGrantOptions>(
            await response.Content.ReadFromJsonAsync<PrivateAccessResourceGrantOptions>());
    }

    private PrivateAccessGrant GrantForResource(
        string resourceId,
        string deploymentId,
        string endpointId) => PrivateAccessGrantFactory.Create(
        Data.TenantId,
        ObjectId.GenerateNewId().ToString(),
        Data.UserId,
        "pole/redis",
        resourceId,
        deploymentId,
        endpointId,
        Data.UserId,
        DateTime.UtcNow,
        DateTime.UtcNow.AddHours(1));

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
                "pole-private-access-test",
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
        // As Complete leaves it: generation 1 applied and observed.
        return deployment with
        {
            ObservedGeneration = 1,
            State = new AppliedResourceDeploymentState(1, now),
        };
    }

    private PrivateAccessGrant Grant(string tenantId, string subject) => PrivateAccessGrantFactory.Create(
        tenantId,
        ObjectId.GenerateNewId().ToString(),
        subject,
        "pole/redis",
        ObjectId.GenerateNewId().ToString(),
        ObjectId.GenerateNewId().ToString(),
        "redis",
        Data.UserId,
        DateTime.UtcNow,
        DateTime.UtcNow.AddHours(1));
}
