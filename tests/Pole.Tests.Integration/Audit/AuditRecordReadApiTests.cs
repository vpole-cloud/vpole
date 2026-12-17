// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Audit.Application.Reads;
using Pole.Features.Audit.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Tenants.Domain;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Audit;

[Collection(IntegrationTestCollection.Global2)]
public sealed class AuditRecordReadApiTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture)
{
    private const string ResourceType = "pole/web-service";
    private const string TenantHistory = "/api/v1/audit-records";
    private static readonly string ResourceId = ObjectId.GenerateNewId().ToString();
    private static readonly AuditRequestContextRecord RequestContext = new(
        "81.2.69.7",
        "AuditReadTest/1.0",
        "session-1",
        new AuditNetworkRecord(
            [new AuditNetworkAttributeRecord(AuditNetworkAttributes.CountryCode, "GB", 0)],
            [
                new AuditNetworkSourceRecord(
                    "DB-IP",
                    "DBIP-Country-Lite",
                    new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
                    "IP Geolocation by DB-IP",
                    "https://db-ip.com"),
            ]));

    private static readonly string Timeline = $"/api/v1/audit-records/resource?resourceType=pole%2Fweb-service&resourceId={ResourceId}";

    [Theory]
    [InlineData(TenantRole.Viewer)]
    [InlineData(TenantRole.Member)]
    public async Task Readers_see_resource_changes_without_restricted_records_and_cannot_read_tenant_history(
        TenantRole role)
    {
        await SeedTimelineAsync();
        await SetMembershipAsync(role);

        var items = await AllTimelineItemsAsync(pageSize: 1);
        using var history = await Client.GetAsync(TenantHistory);

        Assert.Equal(3, items.Count);
        Assert.All(items, item => Assert.Equal(AuditRecordVisibility.ResourceReaders, item.Visibility));
        Assert.All(items, item => Assert.Null(item.RequestContext));
        await AssertProblemAsync(history, "tenant.authorization.permission-required");
    }

    [Theory]
    [InlineData(TenantRole.Admin)]
    [InlineData(TenantRole.Owner)]
    public async Task Administrators_see_restricted_records_and_tenant_history(TenantRole role)
    {
        await SeedTimelineAsync();
        await SetMembershipAsync(role);

        var items = await AllTimelineItemsAsync(pageSize: 2);
        var history = (await Client.GetFromJsonAsync<AuditRecordPage>(TenantHistory))!;

        Assert.Equal(5, items.Count);
        Assert.Contains(items, item => item.Visibility == AuditRecordVisibility.Administrators);
        Assert.Equal(5, history.Items.Length);
        Assert.Null(history.NextCursor);
        Assert.All(
            items.Concat(history.Items),
            item => Assert.Equal("81.2.69.7", item.RequestContext!.ClientAddress));
    }

    [Fact]
    public async Task Request_context_serializes_its_network_attributes_and_sources()
    {
        await SeedTimelineAsync();
        await SetMembershipAsync(TenantRole.Admin);

        using var response = await Client.GetAsync($"{TenantHistory}?pageSize=1");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        var context = json.RootElement.GetProperty("items")[0].GetProperty("requestContext");
        Assert.Equal("81.2.69.7", context.GetProperty("clientAddress").GetString());
        Assert.Equal("AuditReadTest/1.0", context.GetProperty("userAgent").GetString());
        Assert.Equal("session-1", context.GetProperty("sessionId").GetString());
        var attribute = context.GetProperty("network").GetProperty("attributes")[0];
        Assert.Equal("countryCode", attribute.GetProperty("name").GetString());
        Assert.Equal("GB", attribute.GetProperty("value").GetString());
        Assert.Equal(0, attribute.GetProperty("source").GetInt32());
        var source = context.GetProperty("network").GetProperty("sources")[0];
        Assert.Equal("DB-IP", source.GetProperty("provider").GetString());
        Assert.Equal("DBIP-Country-Lite", source.GetProperty("database").GetString());
        Assert.Equal("IP Geolocation by DB-IP", source.GetProperty("attribution").GetString());
        Assert.Equal("https://db-ip.com", source.GetProperty("attributionUrl").GetString());
    }

    [Fact]
    public async Task Platform_admin_without_membership_is_refused_both_reads()
    {
        await SeedTimelineAsync();
        await SetMembershipAsync(null);
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");

        using var timeline = await Client.GetAsync(Timeline);
        using var history = await Client.GetAsync(TenantHistory);

        await AssertProblemAsync(timeline, "tenant.authorization.membership-required");
        await AssertProblemAsync(history, "tenant.authorization.membership-required");
    }

    [Fact]
    public async Task Platform_admin_with_membership_gets_only_that_role()
    {
        await SeedTimelineAsync();
        await SetMembershipAsync(TenantRole.Viewer);
        Client.DefaultRequestHeaders.Add("X-Test-Platform-Admin", "true");

        var items = await AllTimelineItemsAsync(pageSize: 50);
        using var history = await Client.GetAsync(TenantHistory);

        Assert.Equal(3, items.Count);
        await AssertProblemAsync(history, "tenant.authorization.permission-required");
    }

    [Fact]
    public async Task Another_tenants_records_never_appear_for_the_same_resource_id()
    {
        var foreignTenantId = ObjectId.GenerateNewId().ToString();
        await Fixture.Database.TenantAuditRecords()
            .InsertOneAsync(Record(DateTime.UtcNow, AuditRecordVisibility.ResourceReaders, foreignTenantId));

        var timeline = (await Client.GetFromJsonAsync<AuditRecordPage>(Timeline))!;
        var history = (await Client.GetFromJsonAsync<AuditRecordPage>(TenantHistory))!;
        var unknown = (await Client.GetFromJsonAsync<AuditRecordPage>(
            $"/api/v1/audit-records/resource?resourceType=pole%2Fweb-service&resourceId={ObjectId.GenerateNewId()}"))!;

        Assert.Empty(timeline.Items);
        Assert.Empty(history.Items);
        Assert.Empty(unknown.Items);
        Assert.Null(timeline.NextCursor);
    }

    [Fact]
    public async Task Deleted_resource_stays_in_tenant_history_with_recorded_actor_and_values()
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("audit-read"));
        using var create = await Client.PostAsJsonAsync(
            "/api/v1/web-services",
            Data.CreateWebServiceRequest(group.Id, "audit-read").Body);
        Assert.Equal(HttpStatusCode.Accepted, create.StatusCode);
        var serviceId = (await create.Content.ReadFromJsonAsync<CreateWebServiceResponse>())!.WebServiceId;
        using var delete = await Client.DeleteAsync($"/api/v1/web-services/{serviceId}");
        Assert.True(delete.IsSuccessStatusCode, $"Deletion returned {delete.StatusCode}.");

        var history = (await Client.GetFromJsonAsync<AuditRecordPage>(
            $"{TenantHistory}?subjectType=pole%2Fweb-service&actorType=User&actorId={Data.UserId}"))!;
        var timeline = (await Client.GetFromJsonAsync<AuditRecordPage>(
            $"/api/v1/audit-records/resource?resourceType=pole%2Fweb-service&resourceId={serviceId}"))!;

        Assert.Equal(
            ["pole/web-service.deletion-requested", "pole/web-service.created"],
            history.Items.Select(item => item.ActionId));
        Assert.Equal(history.Items.Select(item => item.Id), timeline.Items.Select(item => item.Id));
        var created = history.Items[1];
        var actor = Assert.IsType<UserAuditActorDto>(created.Actor);
        Assert.Equal(Data.UserId, actor.UserId);
        Assert.Equal(serviceId, created.Subjects[0].Id);
        Assert.Contains(created.Changes, change => change.Field == "image.tag" && change.Values?.After is not null);
    }

    [Fact]
    public async Task A_blank_actor_id_matches_every_actor_of_the_type()
    {
        await SeedTimelineAsync();

        var page = (await Client.GetFromJsonAsync<AuditRecordPage>($"{TenantHistory}?actorType=User&actorId="))!;

        Assert.Equal(5, page.Items.Length);
    }

    [Fact]
    public async Task Records_serialize_actor_kind_and_unrecorded_values()
    {
        await Fixture.Database.TenantAuditRecords()
            .InsertOneAsync(
                Record(DateTime.UtcNow, AuditRecordVisibility.ResourceReaders) with
                {
                    Actor = new AutomationAuditActorRecord(
                        "pole/gitops-source",
                        "source-1",
                        "run-1",
                        new UserAuditActorRecord("user-9", null)),
                    Changes =
                    [
                        new AuditChangeRecord("environmentVariables", null),
                        new AuditChangeRecord("replicas", new AuditChangeValuesRecord("1", "2")),
                    ],
                });

        using var json = JsonDocument.Parse(await Client.GetStringAsync(Timeline));

        var item = json.RootElement.GetProperty("items")[0];
        Assert.Equal("Automation", item.GetProperty("actor").GetProperty("kind").GetString());
        Assert.Equal("user-9", item.GetProperty("actor").GetProperty("requestedBy").GetProperty("userId").GetString());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("changes")[0].GetProperty("values").ValueKind);
        Assert.Equal("2", item.GetProperty("changes")[1].GetProperty("values").GetProperty("after").GetString());
        Assert.Equal("ResourceReaders", item.GetProperty("visibility").GetString());
        Assert.False(item.TryGetProperty("traceId", out _));
    }

    [Theory]
    [InlineData("/api/v1/audit-records/resource?resourceType=pole%2Fweb-service")]
    [InlineData("/api/v1/audit-records/resource?resourceType=pole%2Fweb-service&resourceId=x&pageSize=201")]
    [InlineData("/api/v1/audit-records/resource?resourceType=pole%2Fweb-service&resourceId=x&after=not-a-cursor")]
    [InlineData("/api/v1/audit-records?actorId=user-1")]
    [InlineData("/api/v1/audit-records?from=2026-12-09T10:00:00Z&to=2026-12-09T10:00:00Z")]
    [InlineData("/api/v1/audit-records?pageSize=0")]
    [InlineData("/api/v1/audit-records?actorType=Robot")]
    [InlineData("/api/v1/audit-records?actorType=7")]
    public async Task Invalid_queries_are_rejected(string uri)
    {
        using var response = await Client.GetAsync(uri);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private async Task SeedTimelineAsync()
    {
        var now = DateTime.UtcNow;
        var records = Enumerable.Range(0, 5)
            .Select(index => Record(
                now.AddMinutes(-index),
                index % 2 == 1 ? AuditRecordVisibility.Administrators : AuditRecordVisibility.ResourceReaders,
                requestContext: RequestContext))
            .ToArray();
        await Fixture.Database.TenantAuditRecords().InsertManyAsync(records);
    }

    private async Task<List<AuditRecordDto>> AllTimelineItemsAsync(int pageSize)
    {
        var items = new List<AuditRecordDto>();
        string? cursor = null;
        do
        {
            var uri = $"{Timeline}&pageSize={pageSize}" + (cursor is null ? "" : $"&after={Uri.EscapeDataString(cursor)}");
            var page = (await Client.GetFromJsonAsync<AuditRecordPage>(uri))!;
            items.AddRange(page.Items);
            cursor = page.NextCursor;
        } while (cursor is not null);

        Assert.Equal(items.Count, items.Select(item => item.Id).Distinct().Count());
        return items;
    }

    private async Task SetMembershipAsync(TenantRole? role)
    {
        var tenant = await Fixture.DbContext.Tenants.Find(x => x.Id == Data.TenantId).SingleAsync();
        await Fixture.DbContext.Tenants.ReplaceOneAsync(
            x => x.Id == tenant.Id,
            tenant with
            {
                Members = role is { } value
                    ? ImmutableList.Create(TenantFactory.CreateMember(Data.TenantId, Data.UserId, Data.UserEmail, value))
                    : ImmutableList.Create(
                        TenantFactory.CreateMember(
                            Data.TenantId,
                            ObjectId.GenerateNewId().ToString(),
                            "owner@example.test",
                            TenantRole.Owner)),
            });
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, string code)
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(code, json.RootElement.GetProperty("code").GetString());
    }

    private TenantAuditRecord Record(
        DateTime occurredAtUtc,
        AuditRecordVisibility visibility,
        string? tenantId = null,
        AuditRequestContextRecord? requestContext = null) =>
        new(
            ObjectId.GenerateNewId().ToString(),
            tenantId ?? Data.TenantId,
            "pole/web-service.updated",
            new DateTime(occurredAtUtc.Ticks - occurredAtUtc.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc),
            occurredAtUtc.AddDays(30),
            "trace",
            "correlation",
            [new AuditSubjectRecord(ResourceType, ResourceId, "orders", null, null)],
            new UserAuditActorRecord("user-1", "user@example.test"),
            visibility,
            ImmutableList<AuditChangeRecord>.Empty,
            requestContext);
}
