// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using MongoDB.Driver;
using Pole.Features.Audit.Domain;
using Pole.Features.Quotas.Domain;
using Pole.Features.Quotas.Primitives;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Tenants;

[Collection(IntegrationTestCollection.Tenant4)]
public sealed class PlatformTenantAuditTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private const string QuotaUpdated = "pole/tenant-quota.updated";

    [Fact]
    public async Task Creating_a_tenant_records_it_in_the_platform_log_and_in_the_tenant_log()
    {
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");

        using var response = await Client.PostAsJsonAsync("/api/v1/tenants/", new { name = "Audited tenant" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var tenantId = body.RootElement.GetProperty("id").GetString()!;
        var tenant = await Fixture.DbContext.Tenants.Find(item => item.Id == tenantId).SingleAsync();
        var owner = Assert.Single(tenant.Members);
        var platform = Assert.Single(
            await Fixture.Database.PlatformAuditRecordsForAsync("pole/tenant.created", tenantId));
        var tenantRecord = Assert.Single(await Fixture.Database.AuditRecordsForAsync(tenantId, tenantId));
        var actor = new UserAuditActorRecord(Data.UserId, Data.UserEmail);
        Assert.Equal(actor, platform.Actor);
        Assert.Equal(actor, tenantRecord.Actor);
        Assert.Equal(platform.CorrelationId, tenantRecord.CorrelationId);
        Assert.Equal(AuditRecordVisibility.Administrators, tenantRecord.Visibility);
        Assert.Equal(
            [("pole/tenant", tenantId), ("pole/tenant-member", owner.Id)],
            platform.Subjects.Select(subject => (subject.Type, subject.Id)));
        Assert.Equal(
            [
                new AuditChangeRecord("name", new AuditChangeValuesRecord(null, "Audited tenant")),
                new AuditChangeRecord("role", new AuditChangeValuesRecord(null, "Owner")),
            ],
            platform.Changes);
        Assert.Equal(platform.Changes, tenantRecord.Changes);
    }

    [Fact]
    public async Task Quota_changes_record_old_and_new_limits_and_identical_limits_record_nothing()
    {
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");
        var path = $"/api/v1/platform/tenants/{Data.TenantId}/quota";

        using var first = await Client.PutAsJsonAsync(path, Limits(("WebServiceCount", 2)));
        using var identical = await Client.PutAsJsonAsync(path, Limits(("WebServiceCount", 2)));
        using var changed = await Client.PutAsJsonAsync(path, Limits(("WebServiceCount", 3), ("CpuMillis", 500)));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, identical.StatusCode);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        var platform = await Fixture.Database.PlatformAuditRecordsForAsync(QuotaUpdated, Data.TenantId);
        var tenant = (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, Data.TenantId))
            .Where(record => record.ActionId == QuotaUpdated)
            .ToList();
        Assert.Equal(2, platform.Count);
        Assert.Equal(2, tenant.Count);
        Assert.Equal([Value("limits.webServiceCount", "unlimited", "2")], platform[0].Changes);
        Assert.Equal(
            [
                Value("limits.cpuMillis", "unlimited", "500"),
                Value("limits.webServiceCount", "2", "3"),
            ],
            platform[1].Changes);
        Assert.Equal(platform.Select(record => record.Changes), tenant.Select(record => record.Changes));
        Assert.All(tenant, record => Assert.Equal(AuditRecordVisibility.Administrators, record.Visibility));
        Assert.Equal(("pole/tenant", Data.TenantId), (platform[0].Subjects[0].Type, platform[0].Subjects[0].Id));
    }

    [Fact]
    public async Task Concurrent_quota_changes_each_record_the_limit_they_replaced()
    {
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");
        var path = $"/api/v1/platform/tenants/{Data.TenantId}/quota";

        var responses = await Task.WhenAll(
            Enumerable.Range(1, 4).Select(value => Client.PutAsJsonAsync(path, Limits(("WebServiceCount", value)))));

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        foreach (var response in responses)
            response.Dispose();
        var changes = (await Fixture.Database.PlatformAuditRecordsForAsync(QuotaUpdated, Data.TenantId))
            .Select(record => Assert.Single(record.Changes).Values!)
            .ToList();
        Assert.Equal(4, changes.Count);
        Assert.Equal("unlimited", changes[0].Before);
        for (var index = 1; index < changes.Count; index++)
            Assert.Equal(changes[index - 1].After, changes[index].Before);
        var stored = await Fixture.Database
            .GetCollection<TenantQuotaPolicy>("TenantQuotaPolicies")
            .Find(policy => policy.TenantId == Data.TenantId)
            .SingleAsync();
        Assert.Equal(changes[^1].After, Assert.Single(stored.Limits).Value.ToString());
    }

    [Fact]
    public async Task A_stored_limit_no_longer_in_the_catalog_is_recorded_by_name_when_it_is_removed()
    {
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");
        await Fixture.Database
            .GetCollection<TenantQuotaPolicy>("TenantQuotaPolicies")
            .InsertOneAsync(
                new TenantQuotaPolicy(
                    Data.TenantId,
                    [new QuotaValue(new QuotaKey("RemovedLimit"), 5)],
                    DateTime.UtcNow,
                    DateTime.UtcNow));

        using var response = await Client.PutAsJsonAsync(
            $"/api/v1/platform/tenants/{Data.TenantId}/quota",
            Limits(("WebServiceCount", 2)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var record = Assert.Single(await Fixture.Database.PlatformAuditRecordsForAsync(QuotaUpdated, Data.TenantId));
        Assert.Equal(
            [
                new AuditChangeRecord("limits.removedLimit", null),
                Value("limits.webServiceCount", "unlimited", "2"),
            ],
            record.Changes);
    }

    [Fact]
    public async Task Quota_for_an_unknown_tenant_is_not_found_and_records_nothing()
    {
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");

        using var response = await Client.PutAsJsonAsync(
            "/api/v1/platform/tenants/507f1f77bcf86cd799439000/quota",
            Limits(("WebServiceCount", 1)));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(await Fixture.Database.PlatformAuditRecordsForAsync(QuotaUpdated, Data.TenantId));
    }

    private static object Limits(params (string Key, long Value)[] limits) => new
    {
        limits = limits.Select(limit => new { key = limit.Key, value = limit.Value }).ToArray(),
    };

    private static AuditChangeRecord Value(
        string field,
        string before,
        string after) => new(field, new AuditChangeValuesRecord(before, after));
}
