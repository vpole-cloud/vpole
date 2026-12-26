// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using Pole.Features.Audit.Application.Reads;
using Pole.Features.Audit.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceGroups.Domain;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

/// <summary>
///     A resource's Activity timeline under the resource-group read scope. Records keep the group of each subject
///     when the change was accepted, so the timeline needs that group to be visible and outlives the resource; a
///     hidden resource's timeline is an empty page. Other subjects in hidden groups stay on visible records without
///     their ID, name or group, and a subject recorded without a group is seen only by readers of every group.
/// </summary>
[Collection(IntegrationTestCollection.Tenant1)]
public sealed class AuditReadScopeContractTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private const string Type = "pole/web-service";

    private readonly TestResourceGroupAccess groupAccess = new();
    private readonly string visibleId = ObjectId.GenerateNewId().ToString();
    private readonly string hiddenId = ObjectId.GenerateNewId().ToString();
    private readonly string ungroupedId = ObjectId.GenerateNewId().ToString();
    private ResourceGroup visible = null!;
    private ResourceGroup hidden = null!;

    protected override void ConfigureTestServices(IServiceCollection services) => groupAccess.ReplaceIn(services);

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        visible = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("visible"));
        hidden = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("hidden"));
        var now = DateTime.UtcNow;
        // No resource documents exist: every timeline below reads records of resources that are gone.
        await Fixture.Database
            .TenantAuditRecords()
            .InsertManyAsync(
            [
                Record(
                    now,
                    new AuditSubjectRecord(Type, visibleId, "visible-service", visible.Id, null),
                    new AuditSubjectRecord("pole/secret", hiddenId, "hidden-secret", hidden.Id, null),
                    new AuditSubjectRecord("pole/domain-zone", ungroupedId, "zone.example", null, null)),
                Record(
                    now.AddMinutes(-1),
                    new AuditSubjectRecord(Type, visibleId, "visible-service", visible.Id, null)),
                Record(
                    now.AddMinutes(-2),
                    new AuditSubjectRecord("pole/secret", hiddenId, "hidden-secret", hidden.Id, null)),
                Record(
                    now.AddMinutes(-3),
                    new AuditSubjectRecord("pole/domain-zone", ungroupedId, "zone.example", null, null)),
            ]);
    }

    [Fact]
    public async Task A_visible_timeline_hides_its_other_subjects_in_hidden_groups()
    {
        groupAccess.Grant(Data.TenantId, new Dictionary<string, TenantRole> { [visible.Id] = TenantRole.Viewer });

        using var response = await Client.GetAsync(Timeline(Type, visibleId));
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        var page = (await response.Content.ReadFromJsonAsync<AuditRecordPage>())!;

        Assert.Equal(2, page.Items.Length);
        var subjects = page.Items[0].Subjects;
        Assert.Equal(new AuditSubjectDto(Type, visibleId, "visible-service", visible.Id), subjects[0]);
        Assert.Equal(new AuditSubjectDto("pole/secret", null, null, null, true), subjects[1]);
        Assert.Equal(new AuditSubjectDto("pole/domain-zone", ungroupedId, "zone.example", null), subjects[2]);
        Assert.DoesNotContain(hiddenId, body);
        Assert.DoesNotContain("hidden-secret", body);
        Assert.DoesNotContain(hidden.Id, body);
    }

    [Fact]
    public async Task Hidden_and_ungrouped_timelines_are_empty_pages_for_selected_groups()
    {
        groupAccess.Select(Data.TenantId, visible.Id);

        foreach (var (type, id) in new[] { ("pole/secret", hiddenId), ("pole/domain-zone", ungroupedId) })
        {
            var page = (await Client.GetFromJsonAsync<AuditRecordPage>(Timeline(type, id)))!;
            Assert.Empty(page.Items);
            Assert.Null(page.NextCursor);
        }
    }

    [Fact]
    public async Task Readers_of_every_group_see_every_timeline_unredacted()
    {
        groupAccess.Reset(Data.TenantId);

        Assert.Equal(
            2,
            (await Client.GetFromJsonAsync<AuditRecordPage>(Timeline("pole/secret", hiddenId)))!.Items.Length);
        Assert.Equal(
            2,
            (await Client.GetFromJsonAsync<AuditRecordPage>(Timeline("pole/domain-zone", ungroupedId)))!.Items.Length);
        var visiblePage = (await Client.GetFromJsonAsync<AuditRecordPage>(Timeline(Type, visibleId)))!;
        Assert.All(visiblePage.Items.SelectMany(item => item.Subjects), subject => Assert.False(subject.Hidden));
        var history = (await Client.GetFromJsonAsync<AuditRecordPage>("/api/v1/audit-records"))!;
        Assert.Equal(4, history.Items.Length);
        Assert.All(history.Items.SelectMany(item => item.Subjects), subject => Assert.False(subject.Hidden));
    }

    [Fact]
    public async Task A_timeline_needs_a_readable_group()
    {
        groupAccess.Select(Data.TenantId);

        using var response = await Client.GetAsync(Timeline(Type, visibleId));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private static string Timeline(string type, string id) =>
        $"/api/v1/audit-records/resource?resourceType={Uri.EscapeDataString(type)}&resourceId={id}";

    private TenantAuditRecord Record(DateTime occurredAtUtc, params AuditSubjectRecord[] subjects) => new(
        ObjectId.GenerateNewId().ToString(),
        Data.TenantId,
        "pole/web-service.updated",
        new DateTime(occurredAtUtc.Ticks - occurredAtUtc.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc),
        occurredAtUtc.AddDays(30),
        "trace",
        "correlation",
        [.. subjects],
        new UserAuditActorRecord("user-1", "user@example.test"),
        AuditRecordVisibility.ResourceReaders,
        ImmutableList<AuditChangeRecord>.Empty,
        null);
}
