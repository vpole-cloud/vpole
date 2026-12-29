// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Audit.Application.Reads;
using Pole.Features.Audit.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.Tenants.Domain;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Audit;

/// <summary>
///     The audit log from change to read: a WebService change and a PostgreSQL credential read made through the API,
///     then read back by a Viewer, an Admin and a member of another tenant.
/// </summary>
[Collection(IntegrationTestCollection.Global3)]
public sealed class AuditJourneyTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture)
{
    private const string Password = "journey-password-5b1c";
    private const string ConnectionStringRead = "pole/postgresql.connection-string-read";
    private static readonly string ViewerId = ObjectId.GenerateNewId().ToString();
    private static readonly string AdminId = ObjectId.GenerateNewId().ToString();
    private static readonly string ForeignMemberId = ObjectId.GenerateNewId().ToString();

    [Fact]
    public async Task Changes_and_credential_reads_are_visible_only_to_the_readers_allowed_to_see_them()
    {
        var foreignTenantId = await SeedMembersAsync();
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("journey"));
        var serviceId = await ChangeWebServiceAsync(group.Id);
        var clusterId = await CreateAppliedClusterAsync(group.Name);
        using (var read = await Client.GetAsync($"/api/v1/postgres/{clusterId}/connection-string"))
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);

        // A Viewer sees the WebService changes and the cluster's ordinary records, never the credential read,
        // the tenant history or the request context.
        var viewerService = await TimelineAsync(ViewerId, Data.TenantId, "pole%2Fweb-service", serviceId);
        var viewerCluster = await TimelineAsync(ViewerId, Data.TenantId, "pole%2Fpostgresql", clusterId);
        Assert.Equal(
            ["pole/web-service.image-tag-changed", "pole/web-service.created"],
            viewerService.Select(record => record.ActionId));
        Assert.Contains(viewerCluster, record => record.ActionId == "pole/postgresql.created");
        Assert.DoesNotContain(viewerCluster, record => record.ActionId == ConnectionStringRead);
        Assert.All(viewerService.Concat(viewerCluster), record => Assert.Null(record.RequestContext));
        using (var viewerHistory = await SendAsync(ViewerId, Data.TenantId, "/api/v1/audit-records"))
            Assert.Equal(HttpStatusCode.Forbidden, viewerHistory.StatusCode);

        // An Admin sees the credential read on the timeline and in the tenant history, by the user who read it.
        var adminCluster = await TimelineAsync(AdminId, Data.TenantId, "pole%2Fpostgresql", clusterId);
        var history = await HistoryAsync(AdminId, Data.TenantId);
        var credentialRead = Assert.Single(adminCluster, record => record.ActionId == ConnectionStringRead);
        Assert.Equal(AuditRecordVisibility.Administrators, credentialRead.Visibility);
        Assert.Equal(Data.UserId, Assert.IsType<UserAuditActorDto>(credentialRead.Actor).UserId);
        Assert.Contains(history, record => record.Id == credentialRead.Id);
        Assert.Contains(history, record => record.ActionId == "pole/web-service.image-tag-changed");

        // A member of another tenant sees nothing of this tenant, under either tenant.
        Assert.Empty(await TimelineAsync(ForeignMemberId, foreignTenantId, "pole%2Fweb-service", serviceId));
        Assert.Empty(await HistoryAsync(ForeignMemberId, foreignTenantId));
        using (var foreignRead = await SendAsync(
                   ForeignMemberId,
                   Data.TenantId,
                   $"/api/v1/audit-records/resource?resourceType=pole%2Fweb-service&resourceId={serviceId}"))
            Assert.Equal(HttpStatusCode.Forbidden, foreignRead.StatusCode);

        // No record carries the password, whoever reads it.
        var stored = await Fixture.Database
            .TenantAuditRecords()
            .Find(FilterDefinition<TenantAuditRecord>.Empty)
            .ToListAsync();
        Assert.All(stored, record => Assert.DoesNotContain(Password, record.ToBson().ToJson()));
    }

    private async Task<string> SeedMembersAsync()
    {
        var tenant = await Fixture.DbContext.Tenants.Find(item => item.Id == Data.TenantId).SingleAsync();
        await Fixture.DbContext.Tenants.ReplaceOneAsync(
            item => item.Id == tenant.Id,
            tenant with
            {
                Members =
                [
                    TenantFactory.CreateMember(tenant.Id, Data.UserId, Data.UserEmail, TenantRole.Owner),
                    TenantFactory.CreateMember(tenant.Id, ViewerId, "viewer@example.test", TenantRole.Viewer),
                    TenantFactory.CreateMember(tenant.Id, AdminId, "admin@example.test", TenantRole.Admin),
                ],
            });
        var foreign = TenantFactory.Create("Foreign", ObjectId.GenerateNewId().ToString());
        await Fixture.DbContext.Tenants.InsertOneAsync(
            foreign with
            {
                Members =
                [
                    TenantFactory.CreateMember(foreign.Id, ForeignMemberId, "foreign@example.test", TenantRole.Owner),
                ],
            });
        return foreign.Id;
    }

    private async Task<string> ChangeWebServiceAsync(string groupId)
    {
        using var create = await Client.PostAsJsonAsync(
            "/api/v1/web-services",
            Data.CreateWebServiceRequest(groupId, "journey").Body);
        Assert.Equal(HttpStatusCode.Accepted, create.StatusCode);
        var serviceId = (await create.Content.ReadFromJsonAsync<CreateWebServiceResponse>())!.WebServiceId;
        using var update = await Client.PatchAsJsonAsync(
            $"/api/v1/web-services/{serviceId}/image-tag",
            new { tag = "1.28", source = "manual" });
        Assert.Equal(HttpStatusCode.Accepted, update.StatusCode);
        return serviceId;
    }

    /// <summary>Creates a cluster through the API, then marks its deployment applied as a reconciler would.</summary>
    private async Task<string> CreateAppliedClusterAsync(string resourceGroup)
    {
        using var created = await Client.PostAsJsonAsync(
            "/api/v1/postgres/",
            new
            {
                name = "journey-db",
                resourceGroup,
                version = 17,
                instances = 1,
                storage = new { sizeGb = 10, profile = "storage-" + TestData.DefaultStorageProfileId },
                password = Password,
            });
        Assert.True(
            created.StatusCode == HttpStatusCode.Accepted,
            $"{created.StatusCode}: {await created.Content.ReadAsStringAsync()}");
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var clusterId = body.RootElement.GetProperty("id").GetString()!;

        var deployment = await Fixture.DbContext
            .ResourceDeployments
            .Find(item => item.ResourceId == clusterId)
            .SingleAsync();
        var startedAt = deployment.UpdatedAtUtc.AddSeconds(1);
        if (deployment.State is WaitingForRuntimeCellResourceDeploymentState)
        {
            var cell = await Fixture.DbContext
                .RuntimeCells
                .Find(item => item.Id == deployment.RuntimeCellId)
                .SingleAsync();
            await Fixture.DbContext.RuntimeCells.ReplaceOneAsync(
                item => item.Id == cell.Id,
                cell.MarkReady(cell.DesiredGeneration, startedAt));
            deployment = deployment.MarkRuntimeCellReady(startedAt);
            startedAt = deployment.UpdatedAtUtc.AddSeconds(1);
        }

        var claimId = ObjectId.GenerateNewId().ToString();
        var applied = deployment
            .Start(
                deployment.DesiredGeneration,
                ResourceDeploymentOperation.Apply,
                claimId,
                startedAt,
                startedAt.AddMinutes(1))
            .Complete(
                deployment.DesiredGeneration,
                ResourceDeploymentOperation.Apply,
                claimId,
                [
                    ResourceDeploymentEndpoint.Create(
                        "PostgreSql",
                        "journey-db-rw.svc.cluster.local",
                        5432,
                        "postgresql"),
                ],
                startedAt.AddSeconds(1));
        await Fixture.DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == deployment.Id, applied);
        return clusterId;
    }

    private async Task<AuditRecordDto[]> TimelineAsync(
        string userId,
        string tenantId,
        string resourceType,
        string resourceId) => await PageAsync(
        userId,
        tenantId,
        $"/api/v1/audit-records/resource?resourceType={resourceType}&resourceId={resourceId}");

    private Task<AuditRecordDto[]> HistoryAsync(string userId, string tenantId) =>
        PageAsync(userId, tenantId, "/api/v1/audit-records");

    private async Task<AuditRecordDto[]> PageAsync(
        string userId,
        string tenantId,
        string uri)
    {
        using var response = await SendAsync(userId, tenantId, uri);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var page = (await response.Content.ReadFromJsonAsync<AuditRecordPage>())!;
        Assert.Null(page.NextCursor);
        return page.Items;
    }

    private Task<HttpResponseMessage> SendAsync(
        string userId,
        string tenantId,
        string uri)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Remove(TenantHeaders.TenantId);
        request.Headers.Add(TenantHeaders.TenantId, tenantId);
        request.Headers.Add(TestAuthenticationHandler.UserHeader, userId);
        return Client.SendAsync(request);
    }
}
