// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Audit.Application.Reads;
using Pole.Features.Audit.Domain;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Audit;

[Collection(IntegrationTestCollection.Global2)]
public sealed class PlatformAuditRecordReadApiTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture)
{
    private const string PlatformHistory = "/api/v1/platform/audit-records";
    private const string PlatformPeople = PlatformHistory + "/people";

    [Fact]
    public async Task Platform_admin_pages_through_unexpired_records_newest_first()
    {
        var records = await SeedAsync(5);
        await Fixture.Database
            .PlatformAuditRecords()
            .InsertOneAsync(Record(DateTime.UtcNow.AddDays(-2)) with { ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1) });
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");

        var items = new List<PlatformAuditRecordDto>();
        string? cursor = null;
        do
        {
            var page = (await Client.GetFromJsonAsync<PlatformAuditRecordPage>(
                $"{PlatformHistory}?pageSize=2" + (cursor is null ? "" : $"&after={Uri.EscapeDataString(cursor)}")))!;
            items.AddRange(page.Items);
            cursor = page.NextCursor;
        } while (cursor is not null);

        Assert.Equal(records.Select(record => record.Id).Reverse(), items.Select(item => item.Id));
    }

    [Theory]
    [InlineData(PlatformHistory)]
    [InlineData(PlatformPeople)]
    public async Task Tenant_owner_is_refused_and_anonymous_caller_is_unauthenticated(string uri)
    {
        await SeedAsync(1);

        using var owner = await Client.GetAsync(uri);
        using var anonymousRequest = new HttpRequestMessage(HttpMethod.Get, uri);
        anonymousRequest.Headers.Add("X-Test-Unauthenticated", "true");
        using var anonymous = await Client.SendAsync(anonymousRequest);

        Assert.Equal(HttpStatusCode.Forbidden, owner.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    [Fact]
    public async Task Platform_admin_reads_the_people_of_unexpired_records()
    {
        await Fixture.Database
            .PlatformAuditRecords()
            .InsertManyAsync(
            [
                Record(DateTime.UtcNow.AddMinutes(-3)),
                Record(DateTime.UtcNow.AddMinutes(-2)) with { Actor = new UserAuditActorRecord("admin-2", null) },
                Record(DateTime.UtcNow.AddMinutes(-1)) with { Actor = new SystemAuditActorRecord("pole/tenants") },
            ]);
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");

        using var json = JsonDocument.Parse(await Client.GetStringAsync(PlatformPeople));

        Assert.False(json.RootElement.GetProperty("isTruncated").GetBoolean());
        Assert.Equal(
            [("admin-2", null), ("admin-1", "admin@example.test")],
            json.RootElement
                .GetProperty("items")
                .EnumerateArray()
                .Select(item => (item.GetProperty("userId").GetString(), item.GetProperty("email").GetString())));
    }

    [Fact]
    public async Task Platform_admin_reads_no_tenant_records_through_the_platform_log()
    {
        await Fixture.Database
            .TenantAuditRecords()
            .InsertOneAsync(
                new TenantAuditRecord(
                    ObjectId.GenerateNewId().ToString(),
                    Data.TenantId,
                    "pole/web-service.updated",
                    DateTime.UtcNow,
                    DateTime.UtcNow.AddDays(30),
                    "trace",
                    "correlation",
                    [
                        new AuditSubjectRecord(
                            "pole/web-service",
                            ObjectId.GenerateNewId().ToString(),
                            "orders",
                            null,
                            null)
                    ],
                    new UserAuditActorRecord("user-1", null),
                    AuditRecordVisibility.ResourceReaders,
                    [],
                    null));
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");

        var page = (await Client.GetFromJsonAsync<PlatformAuditRecordPage>(PlatformHistory))!;

        Assert.Empty(page.Items);
    }

    [Fact]
    public async Task Records_serialize_without_visibility_or_trace_and_filter_by_actor()
    {
        await Fixture.Database
            .PlatformAuditRecords()
            .InsertManyAsync(
            [
                Record(DateTime.UtcNow) with { Actor = new SystemAuditActorRecord("pole/tenants") },
                Record(DateTime.UtcNow.AddMinutes(-1)),
            ]);
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");

        using var json = JsonDocument.Parse(
            await Client.GetStringAsync($"{PlatformHistory}?actorType=System&actorId=pole%2Ftenants"));

        var item = Assert.Single(json.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("System", item.GetProperty("actor").GetProperty("kind").GetString());
        Assert.Equal("pole/deployment-target", item.GetProperty("subjects")[0].GetProperty("type").GetString());
        Assert.False(item.TryGetProperty("visibility", out _));
        Assert.False(item.TryGetProperty("traceId", out _));
        Assert.False(item.TryGetProperty("tenantId", out _));
        Assert.Equal(JsonValueKind.Null, item.GetProperty("requestContext").ValueKind);
    }

    [Fact]
    public async Task Platform_admins_see_the_request_context()
    {
        await Fixture.Database
            .PlatformAuditRecords()
            .InsertOneAsync(
                Record(DateTime.UtcNow, new AuditRequestContextRecord("81.2.69.7", "AuditReadTest/1.0", "s-1", null)));
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");

        var page = (await Client.GetFromJsonAsync<PlatformAuditRecordPage>(PlatformHistory))!;

        Assert.Equal(
            new AuditRequestContextDto("81.2.69.7", "AuditReadTest/1.0", "s-1", null),
            Assert.Single(page.Items).RequestContext);
    }

    [Theory]
    [InlineData("?actorId=user-1")]
    [InlineData("?from=2026-12-09T10:00:00Z&to=2026-12-09T10:00:00Z")]
    [InlineData("?pageSize=0")]
    [InlineData("?pageSize=201")]
    [InlineData("?after=not-a-cursor")]
    [InlineData("?actorType=Robot")]
    public async Task Invalid_queries_are_rejected(string query)
    {
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");

        using var response = await Client.GetAsync(PlatformHistory + query);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private async Task<PlatformAuditRecord[]> SeedAsync(int count)
    {
        var now = DateTime.UtcNow;
        var records = Enumerable.Range(0, count).Select(index => Record(now.AddMinutes(index - count))).ToArray();
        await Fixture.Database.PlatformAuditRecords().InsertManyAsync(records);
        return records;
    }

    private static PlatformAuditRecord
        Record(DateTime occurredAtUtc, AuditRequestContextRecord? requestContext = null) => new(
        ObjectId.GenerateNewId().ToString(),
        "pole/deployment-target.updated",
        new DateTime(occurredAtUtc.Ticks - occurredAtUtc.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc),
        occurredAtUtc.AddDays(30),
        "trace",
        "correlation",
        [new AuditSubjectRecord("pole/deployment-target", ObjectId.GenerateNewId().ToString(), "lab", null, null)],
        new UserAuditActorRecord("admin-1", "admin@example.test"),
        ImmutableList<AuditChangeRecord>.Empty,
        requestContext);
}
