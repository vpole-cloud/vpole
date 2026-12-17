// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Audit.Application.Mongo;
using Pole.Features.Audit.Application.Reads;
using Pole.Features.Audit.Domain;
using Pole.Features.Audit.Migrations;
using Pole.Features.Core.Multitenancy;
using Xunit;

namespace Pole.Features.Audit.Tests.Integration;

[Collection(nameof(AuditMongoCollection))]
public sealed class LoadAuditRecordPageTests(
    AuditMongoFixture fixture
) : IAsyncLifetime
{
    private const string TenantId = "507f1f77bcf86cd799439011";
    private const string OtherTenantId = "507f1f77bcf86cd799439021";
    private const string ResourceType = "pole/test-resource";
    private const string ResourceId = "507f1f77bcf86cd799439012";
    private static readonly DateTime Now = DateTime.UtcNow;

    public Task InitializeAsync() => fixture.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Records_with_the_same_time_are_neither_skipped_nor_repeated_between_pages()
    {
        var sameTime = Now.AddMinutes(-5);
        var records = Enumerable.Range(0, 7).Select(_ => Record(occurredAtUtc: sameTime)).ToList();
        records.Add(Record(occurredAtUtc: sameTime.AddMinutes(1)));
        records.Add(Record(occurredAtUtc: sameTime.AddMinutes(-1)));
        await fixture.Records.InsertManyAsync(records);

        var pages = await AllPagesAsync(Timeline(includeAdministrators: true), pageSize: 2);

        var expected = records
            .OrderByDescending(record => record.OccurredAtUtc)
            .ThenByDescending(record => ObjectId.Parse(record.Id))
            .Select(record => record.Id);
        Assert.Equal(expected, pages.SelectMany(page => page).Select(record => record.Id));
        Assert.Equal(5, pages.Count);
    }

    [Fact]
    public async Task Readers_never_receive_administrator_records_on_any_page()
    {
        var records = Enumerable.Range(0, 6)
            .Select(index => Record(
                occurredAtUtc: Now.AddMinutes(-index),
                visibility: index % 2 == 0
                    ? AuditRecordVisibility.Administrators
                    : AuditRecordVisibility.ResourceReaders))
            .ToArray();
        await fixture.Records.InsertManyAsync(records);

        var readerPages = await AllPagesAsync(Timeline(includeAdministrators: false), pageSize: 1);
        var adminPages = await AllPagesAsync(Timeline(includeAdministrators: true), pageSize: 4);

        var readerRecords = readerPages.SelectMany(page => page).ToArray();
        Assert.Equal(3, readerRecords.Length);
        Assert.All(readerRecords, record => Assert.Equal(AuditRecordVisibility.ResourceReaders, record.Visibility));
        Assert.Equal(6, adminPages.SelectMany(page => page).Count());
    }

    [Fact]
    public async Task Expired_records_and_other_tenants_are_excluded()
    {
        var current = Record(occurredAtUtc: Now.AddMinutes(-1));
        var expired = Record(occurredAtUtc: Now.AddDays(-2), expiresAtUtc: Now.AddMinutes(-1));
        var foreign = Record(occurredAtUtc: Now.AddMinutes(-1), tenantId: OtherTenantId);
        await fixture.Records.InsertManyAsync([current, expired, foreign]);

        var timeline = await LoadAsync(Timeline(includeAdministrators: true));
        var history = await LoadAsync(History(new HistorySelection(null, null, null, null)));

        Assert.Equal([current.Id], timeline.Items.Select(record => record.Id));
        Assert.Equal([current.Id], history.Items.Select(record => record.Id));
        Assert.Null(timeline.NextCursor);
    }

    [Fact]
    public async Task Tenant_history_filters_by_time_range_actor_and_subject_type()
    {
        var early = Record(occurredAtUtc: Now.AddHours(-3));
        var byUser = Record(occurredAtUtc: Now.AddHours(-2), actor: new UserAuditActorRecord("user-2", null));
        var byToken = Record(
            occurredAtUtc: Now.AddHours(-1),
            actor: new CredentialAuditActorRecord("pole/token", "token-1", "ci"));
        var byBuild = Record(
            occurredAtUtc: Now.AddMinutes(-30),
            actor: new AutomationAuditActorRecord(
                "pole/source-build-configuration",
                "build-1",
                "job-1",
                new UserAuditActorRecord("user-2", null)),
            subjectType: "pole/other-resource");
        await fixture.Records.InsertManyAsync([early, byUser, byToken, byBuild]);

        async Task<string[]> Ids(HistorySelection selection) =>
            (await LoadAsync(History(selection))).Items.Select(record => record.Id).ToArray();

        Assert.Equal(
            [byToken.Id, byUser.Id],
            await Ids(new HistorySelection(Now.AddHours(-2), Now.AddMinutes(-30), null, null)));
        Assert.Equal(
            [byUser.Id],
            await Ids(new HistorySelection(null, null, new AuditActorFilter(AuditActorKind.User, "user-2"), null)));
        Assert.Equal(
            [byUser.Id, early.Id],
            await Ids(new HistorySelection(null, null, new AuditActorFilter(AuditActorKind.User, null), null)));
        Assert.Equal(
            [byToken.Id],
            await Ids(
                new HistorySelection(
                    null,
                    null,
                    new AuditActorFilter(AuditActorKind.Credential, "token-1"),
                    null)));
        Assert.Equal(
            [byBuild.Id],
            await Ids(
                new HistorySelection(
                    null,
                    null,
                    new AuditActorFilter(AuditActorKind.Automation, "build-1"),
                    null)));
        Assert.Empty(
            await Ids(new HistorySelection(null, null, new AuditActorFilter(AuditActorKind.System, null), null)));
        Assert.Equal([byBuild.Id], await Ids(new HistorySelection(null, null, null, "pole/other-resource")));
    }

    [Fact]
    public async Task Resource_timeline_is_empty_for_an_unknown_or_foreign_resource()
    {
        await fixture.Records.InsertOneAsync(Record(occurredAtUtc: Now, tenantId: OtherTenantId));

        var foreign = await LoadAsync(Timeline(includeAdministrators: true));
        var unknown = await LoadAsync(
            new AuditRecordPageQuery(
                TenantReadScope.AllGroups(TenantId),
                new ResourceTimelineSelection(ResourceType, "507f1f77bcf86cd799439099"),
                true,
                null,
                50));

        Assert.Empty(foreign.Items);
        Assert.Null(foreign.NextCursor);
        Assert.Empty(unknown.Items);
        Assert.Null(unknown.NextCursor);
    }

    [Fact]
    public async Task Resource_timeline_needs_the_group_recorded_with_its_subject()
    {
        const string group = "507f1f77bcf86cd799439031";
        const string otherGroup = "507f1f77bcf86cd799439032";
        var grouped = Record(occurredAtUtc: Now, resourceGroupId: group);
        var ungrouped = Record(occurredAtUtc: Now.AddMinutes(-1));
        await fixture.Records.InsertManyAsync([grouped, ungrouped]);

        var all = await LoadAsync(Timeline(true));
        var visible = await LoadAsync(Timeline(true, TenantReadScope.SelectedGroups(TenantId, [group, otherGroup])));
        var hidden = await LoadAsync(Timeline(true, TenantReadScope.SelectedGroups(TenantId, [otherGroup])));

        Assert.Equal([grouped.Id, ungrouped.Id], all.Items.Select(record => record.Id));
        // A subject recorded without a group is the tenant's: only readers of every group see it.
        Assert.Equal([grouped.Id], visible.Items.Select(record => record.Id));
        Assert.Empty(hidden.Items);
        Assert.Null(hidden.NextCursor);
    }

    public static TheoryData<string, string> Plans => new()
    {
        { "timeline", TenantAuditRecordIndexesMigration.ResourceTimelineIndexName },
        { "timeline-groups", TenantAuditRecordIndexesMigration.ResourceTimelineIndexName },
        { "history", TenantAuditRecordIndexesMigration.TenantHistoryIndexName },
        { "history-time", TenantAuditRecordIndexesMigration.TenantHistoryIndexName },
        { "history-actor", TenantAuditRecordIndexesMigration.TenantHistoryIndexName },
        { "history-subject", TenantAuditRecordIndexesMigration.TenantHistoryIndexName },
    };

    [Theory]
    [MemberData(nameof(Plans))]
    public async Task Each_read_uses_its_index_in_sort_order(string read, string index)
    {
        await fixture.Records.InsertManyAsync(
            Enumerable.Range(0, 20)
                .Select(item => Record(
                    occurredAtUtc: Now.AddMinutes(-item),
                    tenantId: item % 2 == 0 ? TenantId : OtherTenantId)));
        var query = read switch
        {
            "timeline" => Timeline(includeAdministrators: false),
            "timeline-groups" => Timeline(
                false,
                TenantReadScope.SelectedGroups(TenantId, ["507f1f77bcf86cd799439031", "507f1f77bcf86cd799439032"])),
            "history" => History(new HistorySelection(null, null, null, null)),
            "history-time" => History(new HistorySelection(Now.AddHours(-1), Now, null, null)),
            "history-actor" => History(
                new HistorySelection(null, null, new AuditActorFilter(AuditActorKind.User, "user-1"), null)),
            "history-subject" => History(new HistorySelection(null, null, null, ResourceType)),
            _ => throw new ArgumentOutOfRangeException(nameof(read)),
        };
        query = query with { After = new AuditRecordCursor(Now.AddMinutes(-3), ObjectId.GenerateNewId().ToString()) };

        var plan = await WinningPlanAsync(query);

        Assert.Contains($"\"indexName\" : \"{index}\"", plan);
        Assert.DoesNotContain("\"SORT\"", plan);
        Assert.DoesNotContain("COLLSCAN", plan);
    }

    private async Task<string> WinningPlanAsync(AuditRecordPageQuery query)
    {
        var collection = fixture.Records;
        var args = new RenderArgs<TenantAuditRecord>(
            collection.DocumentSerializer,
            collection.Settings.SerializerRegistry);
        var explain = await fixture.Database.RunCommandAsync<BsonDocument>(
            new BsonDocument
            {
                ["explain"] = new BsonDocument
                {
                    ["find"] = TenantAuditRecordIndexesMigration.CollectionName,
                    ["filter"] = AuditFilters.Page(query, Now).Render(args),
                    ["sort"] = AuditFilters.NewestFirst.Render(args),
                    ["limit"] = query.PageSize + 1,
                },
                ["verbosity"] = "queryPlanner",
            });
        return explain["queryPlanner"]["winningPlan"].ToJson();
    }

    private async Task<List<IReadOnlyList<TenantAuditRecord>>> AllPagesAsync(AuditRecordPageQuery query, int pageSize)
    {
        var pages = new List<IReadOnlyList<TenantAuditRecord>>();
        AuditRecordCursor? after = null;
        while (true)
        {
            var page = await LoadAsync(query with { After = after, PageSize = pageSize });
            pages.Add(page.Items);
            if (page.NextCursor is null)
                return pages;
            Assert.True(AuditRecordCursor.TryParse(page.NextCursor, out var next));
            after = next;
            Assert.True(pages.Count < 100, "Paging did not terminate.");
        }
    }

    private async Task<AuditRecordPageResult> LoadAsync(AuditRecordPageQuery query)
    {
        await using var services = fixture.CreateServices();
        return await services.GetRequiredService<LoadAuditRecordPage>().LoadAsync(query, CancellationToken.None);
    }

    private static AuditRecordPageQuery Timeline(bool includeAdministrators, TenantReadScope? scope = null) => new(
        scope ?? TenantReadScope.AllGroups(TenantId),
        new ResourceTimelineSelection(ResourceType, ResourceId),
        includeAdministrators,
        null,
        50);

    private static AuditRecordPageQuery History(HistorySelection selection) =>
        new(TenantReadScope.AllGroups(TenantId), selection, true, null, 50);

    private static TenantAuditRecord Record(
        DateTime occurredAtUtc,
        string tenantId = TenantId,
        DateTime? expiresAtUtc = null,
        AuditRecordVisibility visibility = AuditRecordVisibility.ResourceReaders,
        AuditActorRecord? actor = null,
        string subjectType = ResourceType,
        string? resourceGroupId = null)
    {
        var occurred = new DateTime(
            occurredAtUtc.Ticks - occurredAtUtc.Ticks % TimeSpan.TicksPerMillisecond,
            DateTimeKind.Utc);
        return new TenantAuditRecord(
            ObjectId.GenerateNewId().ToString(),
            tenantId,
            AuditMongoFixture.ActionId,
            occurred,
            expiresAtUtc ?? Now.AddDays(30),
            "trace",
            "correlation",
            [new AuditSubjectRecord(subjectType, ResourceId, "orders", resourceGroupId, null)],
            actor ?? new UserAuditActorRecord("user-1", "user@example.test"),
            visibility,
            ImmutableList<AuditChangeRecord>.Empty,
            null);
    }
}
