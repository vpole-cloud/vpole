// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Tenants.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Tenants;

/// <summary>
///     <c>GET /api/v1/tenants/{tenantId}/access</c> through the production API pipeline: the caller's effective
///     permissions are exactly what the authorization behavior enforces, and only a member can read them.
/// </summary>
[Collection(IntegrationTestCollection.Tenant1)]
public sealed class TenantAccessHttpTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private const string MembershipRequired = "tenant.authorization.membership-required";

    [Fact]
    public async Task Each_role_receives_exactly_the_permissions_the_evaluator_allows()
    {
        var catalog = ApiServices.GetRequiredService<TenantPermissionCatalog>();
        Assert.Contains(catalog.Permissions, permission => permission.Scope == TenantPermissionScope.Tenant);
        Assert.Contains(catalog.Permissions, permission => permission.Scope == TenantPermissionScope.ResourceGroup);

        foreach (var role in Enum.GetValues<TenantRole>())
        {
            await SetCurrentUserRoleAsync(Data.TenantId, role);
            using var response = await GetAccessAsync(Data.TenantId);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{role}: {body}");

            using var document = JsonDocument.Parse(body);
            var access = document.RootElement;
            Assert.Equal(Data.TenantId, access.GetProperty("tenantId").GetString());
            Assert.Equal(role.ToString(), access.GetProperty("role").GetString());
            var tenant = Strings(access.GetProperty("tenant"));
            var resourceGroups = access.GetProperty("resourceGroups");
            var all = Strings(resourceGroups.GetProperty("all"));
            Assert.Equal(JsonValueKind.Object, resourceGroups.GetProperty("groups").ValueKind);
            Assert.Empty(resourceGroups.GetProperty("groups").EnumerateObject());
            Assert.Equal(tenant.Order(StringComparer.Ordinal), tenant);
            Assert.Equal(all.Order(StringComparer.Ordinal), all);
            Assert.Equal(tenant.Length, tenant.Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(all.Length, all.Distinct(StringComparer.Ordinal).Count());

            var evaluator = new TenantPermissionEvaluator(
                new TenantContextAccessor
                    { Current = new TenantContext(Data.TenantId, "tenant", role, ResourceGroupRoles.None) },
                catalog,
                new MembershipResourceGroupAccessResolver());
            foreach (var permission in catalog.Permissions)
            {
                var listed = permission.Scope == TenantPermissionScope.ResourceGroup ? all : tenant;
                var other = permission.Scope == TenantPermissionScope.ResourceGroup ? tenant : all;
                Assert.True(
                    listed.Contains(permission.Id) == evaluator.Has(permission.Id),
                    $"{role}: {permission.Id} is listed {listed.Contains(permission.Id)} but evaluated {evaluator.Has(permission.Id)}.");
                Assert.DoesNotContain(permission.Id, other);
            }

            Assert.All(tenant.Concat(all), id => Assert.True(catalog.Contains(id), id));
        }
    }

    [Fact]
    public async Task The_route_selects_the_tenant_without_a_tenant_header()
    {
        await SetCurrentUserRoleAsync(Data.TenantId, TenantRole.Viewer);
        var other = await InsertTenantAsync(Data.UserId, TenantRole.Owner);

        using var response = await GetAccessAsync(
            other,
            request =>
            {
                request.Headers.Remove(TenantHeaders.TenantId);
                request.Headers.Add(TenantHeaders.TenantId, Data.TenantId);
            });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(other, document.RootElement.GetProperty("tenantId").GetString());
        Assert.Equal(nameof(TenantRole.Owner), document.RootElement.GetProperty("role").GetString());
    }

    [Fact]
    public async Task A_non_member_and_an_unknown_tenant_receive_the_same_refusal()
    {
        var foreign = await InsertTenantAsync("someone", TenantRole.Owner);

        using (var nonMember = await GetAccessAsync(foreign))
            await AssertMembershipRequiredAsync(nonMember, foreign);
        using (var platformAdmin = await GetAccessAsync(
                   foreign,
                   request => request.Headers.Add("X-Test-Platform-Admin", "true")))
            await AssertMembershipRequiredAsync(platformAdmin, foreign);

        var unknown = ObjectId.GenerateNewId().ToString();
        using (var missing = await GetAccessAsync(unknown))
            await AssertMembershipRequiredAsync(missing, unknown);
    }

    [Fact]
    public async Task Anonymous_callers_and_malformed_tenant_ids_are_rejected()
    {
        using (var anonymous = await GetAccessAsync(
                   Data.TenantId,
                   request => request.Headers.Add("X-Test-Unauthenticated", "true")))
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        using var malformed = await GetAccessAsync("not-an-object-id");
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
    }

    private static async Task AssertMembershipRequiredAsync(HttpResponseMessage response, string tenantId)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, body);
        using var problem = JsonDocument.Parse(body);
        Assert.Equal(MembershipRequired, problem.RootElement.GetProperty("code").GetString());
        Assert.Equal(tenantId, problem.RootElement.GetProperty("tenantId").GetString());
    }

    private Task<HttpResponseMessage> GetAccessAsync(string tenantId, Action<HttpRequestMessage>? configure = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/tenants/{tenantId}/access");
        configure?.Invoke(request);
        return Client.SendAsync(request);
    }

    private static string[] Strings(JsonElement array) =>
        array.EnumerateArray().Select(item => item.GetString()!).ToArray();

    private async Task<string> InsertTenantAsync(string userId, TenantRole role)
    {
        var tenant = TenantFactory.Create("access tenant");
        tenant = tenant with
        {
            Members = [TenantFactory.CreateMember(tenant.Id, userId, $"{userId}@example.test", role)],
        };
        await Fixture.DbContext.Tenants.InsertOneAsync(tenant);
        return tenant.Id;
    }

    private async Task SetCurrentUserRoleAsync(string tenantId, TenantRole role)
    {
        var tenant = await Fixture.DbContext.Tenants.Find(t => t.Id == tenantId).SingleAsync();
        await Fixture.DbContext.Tenants.ReplaceOneAsync(
            t => t.Id == tenantId,
            tenant with
            {
                Members = tenant.Members
                    .Select(member => member.UserId == Data.UserId ? member with { Role = role } : member)
                    .ToImmutableList(),
            });
    }
}
