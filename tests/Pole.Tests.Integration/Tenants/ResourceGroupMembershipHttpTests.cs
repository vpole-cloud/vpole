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
using Pole.Features.Tenants.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Tenants;

/// <summary>A stored membership with resource-group roles through the production middleware, pipeline and resolver.</summary>
[Collection(IntegrationTestCollection.Tenant1)]
public sealed class ResourceGroupMembershipHttpTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private ResourceGroup assigned = null!;
    private ResourceGroup hidden = null!;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        assigned = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("assigned"));
        hidden = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("hidden"));
    }

    [Fact]
    public async Task A_member_of_one_group_sees_the_tenant_and_only_that_group()
    {
        await SetRolesAsync(null, TenantRole.Viewer);

        using var tenants = JsonDocument.Parse(await GetAsync("/api/v1/tenants", HttpStatusCode.OK));
        var tenant = tenants.RootElement
            .EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == Data.TenantId);
        Assert.Equal(JsonValueKind.Null, tenant.GetProperty("role").ValueKind);

        using var groups = JsonDocument.Parse(
            await GetAsync("/api/v1/resource-groups?pageNumber=1&pageSize=50", HttpStatusCode.OK));
        Assert.Equal(
            assigned.Id,
            Assert.Single(groups.RootElement.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());
        await GetAsync($"/api/v1/resource-groups/{assigned.Id}", HttpStatusCode.OK);
        await GetAsync($"/api/v1/resource-groups/{hidden.Id}", HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(
        "/api/v1/compute-profiles/available?resourceType=pole/redis&deploymentTargetId=" +
        TestData.DefaultDeploymentTargetId)]
    [InlineData(
        "/api/v1/storage-profiles?resourceType=pole/redis&deploymentTargetId=" + TestData.DefaultDeploymentTargetId)]
    [InlineData("/api/v1/deployment-targets/available?resourceType=pole/web-service&requiresPublicIngress=false")]
    [InlineData("/api/v1/cluster")]
    [InlineData("/api/v1/search?query=group&pageNumber=1&pageSize=10")]
    [InlineData("/api/v1/private-access/grants")]
    public async Task A_member_of_one_group_uses_what_every_member_needs(string route)
    {
        await SetRolesAsync(null, TenantRole.Viewer);

        await GetAsync(route, HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_admin_of_one_group_does_not_manage_the_tenants_members()
    {
        await SetRolesAsync(null, TenantRole.Admin);
        var tenant = await Fixture.DbContext.Tenants.Find(item => item.Id == Data.TenantId).SingleAsync();
        var members = $"/api/v1/tenants/{Data.TenantId}/members";
        var own = $"{members}/{tenant.Members.Single().Id}";

        foreach (var (method, route, body) in new (HttpMethod, string, object?)[]
                 {
                     (HttpMethod.Get, members, null),
                     (HttpMethod.Put, own,
                         new { role = "Owner", resourceGroupRoles = Array.Empty<object>(), expectedRevision = 1 }),
                     (HttpMethod.Delete, own, null),
                     (HttpMethod.Get, $"/api/v1/tenants/{Data.TenantId}/invitations", null),
                     (HttpMethod.Post, $"/api/v1/tenants/{Data.TenantId}/invitations", new
                     {
                         email = "new@example.test", role = "Admin", resourceGroupRoles = Array.Empty<object>()
                     }),
                     (HttpMethod.Delete, $"/api/v1/resource-groups/{assigned.Id}", null),
                 })
        {
            using var request = new HttpRequestMessage(method, route);
            if (body is not null)
                request.Content = JsonContent.Create(body);
            using var response = await Client.SendAsync(request);
            Assert.True(
                response.StatusCode == HttpStatusCode.Forbidden,
                $"{method} {route}: {response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        }

        Assert.Equal(
            tenant.ToJson(),
            (await Fixture.DbContext.Tenants.Find(item => item.Id == Data.TenantId).SingleAsync()).ToJson());
    }

    [Fact]
    public async Task The_group_role_decides_writes_in_its_group()
    {
        foreach (var (tenantWide, inGroup, expected) in new (TenantRole?, TenantRole, HttpStatusCode)[]
                 {
                     (null, TenantRole.Viewer, HttpStatusCode.Forbidden),
                     (null, TenantRole.Member, HttpStatusCode.OK),
                     (TenantRole.Viewer, TenantRole.Member, HttpStatusCode.OK),
                     (TenantRole.Member, TenantRole.Viewer, HttpStatusCode.OK),
                 })
        {
            await SetRolesAsync(tenantWide, inGroup);
            using var response = await Client.PutAsJsonAsync(
                $"/api/v1/resource-groups/{assigned.Id}",
                new { description = $"{tenantWide} {inGroup}", tags = Array.Empty<string>() });
            Assert.True(
                response.StatusCode == expected,
                $"{tenantWide}/{inGroup}: {response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        }
    }

    /// <summary>The console reads this answer, so it must list exactly what the evaluator enforces.</summary>
    [Theory]
    [InlineData(null, TenantRole.Viewer)]
    [InlineData(null, TenantRole.Admin)]
    [InlineData(TenantRole.Viewer, TenantRole.Member)]
    [InlineData(TenantRole.Owner, TenantRole.Viewer)]
    public async Task The_access_answer_equals_the_evaluated_permissions(TenantRole? tenantWide, TenantRole inGroup)
    {
        await SetRolesAsync(tenantWide, inGroup);
        var catalog = ApiServices.GetRequiredService<TenantPermissionCatalog>();
        var evaluator = ApiServices.GetRequiredService<TenantPermissionEvaluatorFactory>()
            .For(
                new TenantContext(
                    Data.TenantId,
                    "tenant",
                    tenantWide,
                    new ResourceGroupRoles([KeyValuePair.Create(assigned.Id, inGroup)])));

        using var document = JsonDocument.Parse(
            await GetAsync($"/api/v1/tenants/{Data.TenantId}/access", HttpStatusCode.OK));

        var access = document.RootElement;
        Assert.Equal(tenantWide?.ToString(), access.GetProperty("role").GetString());
        var tenant = Strings(access.GetProperty("tenant"));
        var all = Strings(access.GetProperty("resourceGroups").GetProperty("all"));
        var groups = access.GetProperty("resourceGroups").GetProperty("groups");
        var added = groups.TryGetProperty(assigned.Id, out var listed) ? Strings(listed) : [];
        Assert.False(groups.TryGetProperty(hidden.Id, out _));
        Assert.Empty(all.Intersect(added));
        foreach (var permission in catalog.Permissions)
        {
            if (permission.Scope != TenantPermissionScope.ResourceGroup)
            {
                Assert.True(tenant.Contains(permission.Id) == evaluator.Has(permission.Id), permission.Id);
                continue;
            }

            Assert.DoesNotContain(permission.Id, tenant);
            Assert.True(all.Contains(permission.Id) == evaluator.Has(permission.Id, hidden.Id), permission.Id);
            Assert.True(
                (all.Contains(permission.Id) || added.Contains(permission.Id)) ==
                evaluator.Has(permission.Id, assigned.Id),
                permission.Id);
        }
    }

    private static string[] Strings(JsonElement array) =>
        array.EnumerateArray().Select(item => item.GetString()!).ToArray();

    private async Task<string> GetAsync(string route, HttpStatusCode expected)
    {
        using var response = await Client.GetAsync(route);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{route}: {response.StatusCode} {body}");
        return body;
    }

    private Task SetRolesAsync(TenantRole? tenantWide, TenantRole inGroup)
    {
        var member = TenantFactory.CreateMember(Data.TenantId, Data.UserId, Data.UserEmail, TenantRole.Viewer) with
        {
            Role = tenantWide,
            ResourceGroupRoles = [new TenantMemberGroupRole(assigned.Id, inGroup)],
        };
        return Fixture.DbContext.Tenants.UpdateOneAsync(
            tenant => tenant.Id == Data.TenantId,
            Builders<Tenant>.Update.Set(tenant => tenant.Members, [member]));
    }
}
