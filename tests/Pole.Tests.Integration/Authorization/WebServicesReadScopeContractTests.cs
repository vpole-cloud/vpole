// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.WebServices.Application;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

[Collection(IntegrationTestCollection.Tenant1)]
public sealed class WebServicesReadScopeContractTests(
    MongoReplicaSetFixture fixture
) : ResourceGroupReadScopeContractTestBase(fixture)
{
    private const string Route = "/api/v1/web-services";
    private const long StaleRevision = 999;

    protected override string CollectionRoute => Route;

    protected override async Task<string> SeedResourceAsync(string tenantId, string resourceGroupId, string name)
    {
        var service = await Fixture.DbContext.InsertWebServiceAsync(
            Data.SeedWebService(resourceGroupId, tenantId, name, GuardedAction.NewId()));
        return service.Id;
    }

    protected override Task<long> CountResourcesAsync(string tenantId) =>
        Fixture.Database.WebServices().CountDocumentsAsync(service => service.TenantId == tenantId);

    protected override IEnumerable<string> ReadRoutes(string resourceId) =>
    [
        $"{Route}/{resourceId}",
        $"{Route}/{resourceId}/releases",
        $"{Route}/{resourceId}/deployments",
        $"{Route}/{resourceId}/deployment-tokens",
    ];

    protected override IEnumerable<string> NestedReadRoutes(string resourceId) =>
        [$"{Route}/{resourceId}/deployments/{GuardedAction.NewId()}/hostnames"];

    protected override string ResourceNotFoundCode => "web-services.not-found";

    protected override async Task<string> StoredStateAsync(string tenantId, string resourceId)
    {
        var service = await Fixture.Database.WebServices()
            .Find(item => item.TenantId == tenantId && item.Id == resourceId)
            .SingleAsync();
        var tokens = await Fixture.Database.WebServiceDeploymentTokens()
            .CountDocumentsAsync(token => token.TenantId == tenantId && token.WebServiceId == resourceId);
        return $"revision={service.Revision};active={service.ActiveRevision};tokens={tokens}";
    }

    protected override IEnumerable<GuardedAction> Writes(string resourceId)
    {
        var deployment = $"{Route}/{resourceId}/deployments/{GuardedAction.NewId()}";
        return
        [
            ProbeWrite(resourceId),
            Write("delete", "DELETE", $"{Route}/{resourceId}", WebServicesPermissions.Delete),
            Write("redeploy", "POST", $"{Route}/{resourceId}/redeploy?expectedRevision={StaleRevision}"),
            Write(
                "rollback",
                "POST",
                $"{Route}/{resourceId}/rollback",
                body: new { targetRevision = 1, expectedRevision = StaleRevision }),
            Write(
                "add deployment",
                "POST",
                $"{Route}/{resourceId}/deployments",
                body: new { deploymentTargetId = TestData.DefaultDeploymentTargetId, fixedReplicas = 1 }),
            Write("update deployment", "PUT", deployment, body: new { fixedReplicas = 1 }),
            Write("delete deployment", "DELETE", deployment),
            Write(
                "retry deployment",
                "POST",
                $"{deployment}/retry",
                body: new { expectedDeploymentRevision = 1, expectedOperation = "Apply" }),
            Write(
                "add hostname",
                "POST",
                $"{deployment}/hostnames",
                body: new { tenantDomainZoneId = GuardedAction.NewId(), relativeName = "www", technicalName = "www" }),
            Write("delete hostname", "DELETE", $"{deployment}/hostnames/{GuardedAction.NewId()}"),
            new GuardedAction(
                "create deployment token",
                "POST",
                $"{Route}/{resourceId}/deployment-tokens",
                WebServicesPermissions.DeploymentTokensManage,
                TenantRole.Admin,
                new { name = "ci" }),
            new GuardedAction(
                "revoke deployment token",
                "DELETE",
                $"{Route}/{resourceId}/deployment-tokens/{GuardedAction.NewId()}",
                WebServicesPermissions.DeploymentTokensManage,
                TenantRole.Admin),
        ];
    }

    /// <summary>
    ///     The image tag is a credential operation, which the pipeline does not authorize; its signed-in path applies
    ///     the same resource-group check and keeps its own 403.
    /// </summary>
    [Fact]
    public async Task The_signed_in_image_tag_update_follows_the_read_scope_and_the_group_role()
    {
        GroupAccess.Grant(
            Data.TenantId,
            new Dictionary<string, TenantRole> { [VisibleA.Id] = TenantRole.Viewer });
        var visible = IdsIn(VisibleA.Id)[0];
        var hidden = IdsIn(Hidden.Id)[0];
        var body = new { tag = "1.2", source = "test" };

        var before = await StoredStateAsync(Data.TenantId, hidden);
        Assert.Contains(
            ResourceNotFoundCode,
            await AssertNotFoundAsync(HttpMethod.Patch, $"{Route}/{hidden}/image-tag", body));
        Assert.Equal(before, await StoredStateAsync(Data.TenantId, hidden));

        before = await StoredStateAsync(Data.TenantId, visible);
        using (var denied = await SendAsync(HttpMethod.Patch, $"{Route}/{visible}/image-tag", body))
        {
            var content = await denied.Content.ReadAsStringAsync();
            Assert.True(denied.StatusCode == HttpStatusCode.Forbidden, $"{denied.StatusCode} {content}");
            Assert.Contains("web-services.image-tag.forbidden", content);
        }

        Assert.Equal(before, await StoredStateAsync(Data.TenantId, visible));
    }

    // A stale expected revision is a conflict once the caller is authorized; it changes nothing.
    protected override GuardedAction ProbeWrite(string resourceId)
    {
        var spec = TestData.ValidWebServiceSpec();
        return Write(
            "update",
            "PUT",
            $"{Route}/{resourceId}",
            body: new
            {
                spec,
                tags = Array.Empty<string>(),
                exposure = "Private",
                expectedRevision = StaleRevision,
            });
    }

    protected override GuardedAction Create(string resourceGroupId) => Write(
        "create",
        "POST",
        Route,
        body: new
        {
            name = "scoped-create",
            resourceGroupId,
            tags = Array.Empty<string>(),
            placement = new
            {
                isolationScopeId = (string?)null,
                targets = new[]
                {
                    new
                    {
                        deploymentTargetId = TestData.DefaultDeploymentTargetId,
                        fixedReplicas = 1,
                        computeProfileId = (string?)null,
                    },
                },
            },
            spec = TestData.ValidWebServiceSpec(),
        });

    private static GuardedAction Write(
        string name,
        string method,
        string route,
        string permission = WebServicesPermissions.Write,
        object? body = null) => new(name, method, route, permission, TenantRole.Member, body);
}
