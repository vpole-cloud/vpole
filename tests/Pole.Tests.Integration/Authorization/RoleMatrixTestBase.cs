// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Tenants.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

/// <summary>An HTTP action guarded by a tenant permission. Route IDs need not exist.</summary>
public sealed record GuardedAction(
    string Name,
    string Method,
    string Route,
    string Permission,
    TenantRole MinimumRole,
    object? Body = null,
    string? IfMatch = null
)
{
    public override string ToString() => Name;

    public static string NewId() => ObjectId.GenerateNewId().ToString();
}

/// <summary>
///     Proves each built-in role, an unauthenticated caller, a non-member platform administrator and a
///     caller selecting another tenant against the production API pipeline. A feature adds its own
///     subclass with its guarded actions.
/// </summary>
public abstract class RoleMatrixTestBase(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private const string PermissionRequired = "tenant.authorization.permission-required";

    /// <summary>
    ///     Replaces route placeholders with resources the test seeds. An operation on an existing group-owned
    ///     resource is authorized in that resource's group, so it needs a real resource to reach the check.
    /// </summary>
    protected virtual Task<GuardedAction> PrepareAsync(GuardedAction action) => Task.FromResult(action);

    protected async Task AssertRoleMatrixAsync(GuardedAction action)
    {
        action = await PrepareAsync(action);
        foreach (var role in Enum.GetValues<TenantRole>())
        {
            await SetCurrentUserRoleAsync(role);
            using var response = await SendAsync(action);
            var body = await response.Content.ReadAsStringAsync();
            if (role < action.MinimumRole)
            {
                Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{role}: {body}");
                Assert.Contains(PermissionRequired, body);
                Assert.Contains(action.Permission, body);
            }
            else
            {
                Assert.True(
                    response.StatusCode != HttpStatusCode.Forbidden,
                    $"{role} must pass authorization for {action}: {body}");
            }
        }

        using (var unauthenticated = await SendAsync(
                   action,
                   request => request.Headers.Add("X-Test-Unauthenticated", "true")))
            Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);

        var otherTenant = await InsertTenantWithoutCallerAsync();
        using (var crossTenant = await SendAsync(action, request => SelectTenant(request, otherTenant)))
            await AssertMembershipRequired(crossTenant);

        using (var platformAdmin = await SendAsync(
                   action,
                   request =>
                   {
                       SelectTenant(request, otherTenant);
                       request.Headers.Add("X-Test-Platform-Admin", "true");
                   }))
            await AssertMembershipRequired(platformAdmin);
    }

    private static async Task AssertMembershipRequired(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("tenant.authorization.membership-required", await response.Content.ReadAsStringAsync());
    }

    private static void SelectTenant(HttpRequestMessage request, string tenantId)
    {
        request.Headers.Remove(TenantHeaders.TenantId);
        request.Headers.Add(TenantHeaders.TenantId, tenantId);
    }

    private Task<HttpResponseMessage> SendAsync(GuardedAction action, Action<HttpRequestMessage>? configure = null)
    {
        var request = new HttpRequestMessage(new HttpMethod(action.Method), action.Route);
        if (action.Body is not null)
            request.Content = JsonContent.Create(action.Body);
        configure?.Invoke(request);
        return Client.SendAsync(request);
    }

    private async Task<string> InsertTenantWithoutCallerAsync()
    {
        var tenant = TenantFactory.Create("other tenant");
        tenant = tenant with
        {
            Members = [TenantFactory.CreateMember(tenant.Id, "someone", "someone@example.test", TenantRole.Owner)],
        };
        await Fixture.DbContext.Tenants.InsertOneAsync(tenant);
        return tenant.Id;
    }

    private async Task SetCurrentUserRoleAsync(TenantRole role)
    {
        var tenant = await Fixture.DbContext.Tenants.Find(t => t.Id == Data.TenantId).SingleAsync();
        await Fixture.DbContext.Tenants.ReplaceOneAsync(
            t => t.Id == Data.TenantId,
            tenant with
            {
                Members = tenant.Members
                    .Select(member => member.UserId == Data.UserId ? member with { Role = role } : member)
                    .ToImmutableList(),
            });
    }
}
