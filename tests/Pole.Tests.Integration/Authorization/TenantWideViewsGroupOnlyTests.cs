// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Pole.Features.Audit.Application;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Domains.Application;
using Pole.Features.GitOps.Application;
using Pole.Features.GitProviders.Application;
using Pole.Features.PrivateAccess.Application;
using Pole.Features.Quotas.Application;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

/// <summary>
///     A member of selected groups only, even as Owner there, holds no tenant-wide role, so every tenant-wide
///     view refuses it through the production middleware and pipeline; reads inside its group still work.
/// </summary>
[Collection(IntegrationTestCollection.Tenant1)]
public sealed class TenantWideViewsGroupOnlyTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private const string PermissionRequired = "tenant.authorization.permission-required";

    private readonly TestResourceGroupAccess groupAccess = new();

    public static TheoryData<string, string> TenantWideViews =>
        new()
        {
            { "/api/v1/domain-zones", DomainsPermissions.Read },
            { $"/api/v1/domain-zones/{GuardedAction.NewId()}", DomainsPermissions.Read },
            { $"/api/v1/domain-zones/{GuardedAction.NewId()}/bindings", DomainsPermissions.Read },
            { "/api/v1/gitops/sources", GitOpsPermissions.Read },
            { $"/api/v1/gitops/sources/{GuardedAction.NewId()}/runs", GitOpsPermissions.Read },
            { $"/api/v1/gitops/sources/{GuardedAction.NewId()}/resources", GitOpsPermissions.Read },
            { "/api/v1/git-provider-connections", GitProvidersPermissions.Read },
            { "/api/v1/tenant-quotas/usage", QuotasPermissions.Read },
            { "/api/v1/audit-records", AuditPermissions.TenantRead },
            { "/api/v1/private-access/grants/manage", PrivateAccessPermissions.GrantsManage },
        };

    protected override void ConfigureTestServices(IServiceCollection services) => groupAccess.ReplaceIn(services);

    [Theory]
    [MemberData(nameof(TenantWideViews))]
    public async Task A_group_only_member_cannot_read_a_tenant_wide_view(string route, string permission)
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("group-only"));
        groupAccess.GrantGroupOnly(Data.TenantId, new Dictionary<string, TenantRole> { [group.Id] = TenantRole.Admin });

        using (var refused = await Client.GetAsync(route))
        {
            var body = await refused.Content.ReadAsStringAsync();
            Assert.True(refused.StatusCode == HttpStatusCode.Forbidden, $"{route}: {refused.StatusCode} {body}");
            Assert.Contains(PermissionRequired, body);
            Assert.Contains(permission, body);
        }

        // The same membership reads inside its group, and a tenant-wide role reads the view.
        using (var groupRead = await Client.GetAsync("/api/v1/backups/destinations"))
            Assert.Equal(HttpStatusCode.OK, groupRead.StatusCode);
        groupAccess.Reset(Data.TenantId);
        using var tenantWide = await Client.GetAsync(route);
        Assert.NotEqual(HttpStatusCode.Forbidden, tenantWide.StatusCode);
    }
}
