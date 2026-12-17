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
using Xunit;

namespace Pole.Features.Audit.Tests.Integration;

[Collection(nameof(AuditMongoCollection))]
public sealed class LoadPlatformAuditRecordPageTests(
    AuditMongoFixture fixture
) : IAsyncLifetime
{
    private const string TargetType = "pole/test-target";
    private static readonly DateTime Now = DateTime.UtcNow;
    private static readonly HistorySelection Everything = new(null, null, null, null);

    public Task InitializeAsync() => fixture.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Records_with_the_same_time_are_neither_skipped_nor_repeated_and_expired_ones_are_excluded()
    {
        var sameTime = Now.AddMinutes(-5);
        var records = Enumerable.Range(0, 5).Select(_ => Record(sameTime)).ToList();
        records.Add(Record(sameTime.AddMinutes(1)));
        var expired = Record(Now.AddDays(-2), expiresAtUtc: Now.AddMinutes(-1));
        await fixture.PlatformRecords.InsertManyAsync([..records, expired]);

        var items = new List<PlatformAuditRecord>();
        AuditRecordCursor? after = null;
        var pages = 0;
        do
        {
            var page = await LoadAsync(new PlatformAuditRecordPageQuery(Everything, after, 2));
            items.AddRange(page.Items);
            after = page.NextCursor is { } next && AuditRecordCursor.TryParse(next, out var parsed) ? parsed : null;
            pages++;
        } while (after is not null);

        var expected = records
            .OrderByDescending(record => record.OccurredAtUtc)
            .ThenByDescending(record => ObjectId.Parse(record.Id))
            .Select(record => record.Id);
        Assert.Equal(expected, items.Select(record => record.Id));
        Assert.Equal(3, pages);
    }

    [Fact]
    public async Task History_filters_by_time_range_actor_and_subject_type()
    {
        var early = Record(Now.AddHours(-3));
        var bySystem = Record(Now.AddHours(-2), actor: new SystemAuditActorRecord("pole/tenants"));
        var onTenant = Record(Now.AddHours(-1), subjectType: "pole/tenant");
        await fixture.PlatformRecords.InsertManyAsync([early, bySystem, onTenant]);

        async Task<string[]> Ids(HistorySelection selection) =>
            (await LoadAsync(new PlatformAuditRecordPageQuery(selection, null, 50)))
            .Items.Select(record => record.Id)
            .ToArray();

        Assert.Equal([bySystem.Id], await Ids(new HistorySelection(Now.AddHours(-2), Now.AddHours(-1), null, null)));
        Assert.Equal(
            [bySystem.Id],
            await Ids(
                new HistorySelection(null, null, new AuditActorFilter(AuditActorKind.System, "pole/tenants"), null)));
        Assert.Equal(
            [onTenant.Id, early.Id],
            await Ids(new HistorySelection(null, null, new AuditActorFilter(AuditActorKind.User, "admin-1"), null)));
        Assert.Equal([onTenant.Id], await Ids(new HistorySelection(null, null, null, "pole/tenant")));
    }

    [Theory]
    [InlineData("history")]
    [InlineData("history-time")]
    [InlineData("history-actor")]
    [InlineData("history-subject")]
    public async Task Each_read_uses_the_history_index_in_sort_order(string read)
    {
        await fixture.PlatformRecords.InsertManyAsync(
            Enumerable.Range(0, 20).Select(item => Record(Now.AddMinutes(-item))));
        var selection = read switch
        {
            "history" => Everything,
            "history-time" => new HistorySelection(Now.AddHours(-1), Now, null, null),
            "history-actor" => new HistorySelection(
                null,
                null,
                new AuditActorFilter(AuditActorKind.User, "admin-1"),
                null),
            "history-subject" => new HistorySelection(null, null, null, TargetType),
            _ => throw new ArgumentOutOfRangeException(nameof(read)),
        };
        var query = new PlatformAuditRecordPageQuery(
            selection,
            new AuditRecordCursor(Now.AddMinutes(-3), ObjectId.GenerateNewId().ToString()),
            50);
        var collection = fixture.PlatformRecords;
        var args = new RenderArgs<PlatformAuditRecord>(
            collection.DocumentSerializer,
            collection.Settings.SerializerRegistry);

        var explain = await fixture.Database.RunCommandAsync<BsonDocument>(
            new BsonDocument
            {
                ["explain"] = new BsonDocument
                {
                    ["find"] = PlatformAuditRecordIndexesMigration.CollectionName,
                    ["filter"] = AuditFilters.PlatformPage(query, Now).Render(args),
                    ["sort"] = AuditFilters.PlatformNewestFirst.Render(args),
                    ["limit"] = query.PageSize + 1,
                },
                ["verbosity"] = "queryPlanner",
            });

        var plan = explain["queryPlanner"]["winningPlan"].ToJson();
        Assert.Contains($"\"indexName\" : \"{PlatformAuditRecordIndexesMigration.HistoryIndexName}\"", plan);
        Assert.DoesNotContain("\"SORT\"", plan);
        Assert.DoesNotContain("COLLSCAN", plan);
    }

    private async Task<PlatformAuditRecordPageResult> LoadAsync(PlatformAuditRecordPageQuery query)
    {
        await using var services = fixture.CreateServices();
        return await services.GetRequiredService<LoadPlatformAuditRecordPage>().LoadAsync(
            query,
            CancellationToken.None);
    }

    private static PlatformAuditRecord Record(
        DateTime occurredAtUtc,
        DateTime? expiresAtUtc = null,
        AuditActorRecord? actor = null,
        string subjectType = TargetType) => new(
        ObjectId.GenerateNewId().ToString(),
        AuditMongoFixture.PlatformActionId,
        new DateTime(occurredAtUtc.Ticks - occurredAtUtc.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc),
        expiresAtUtc ?? Now.AddDays(30),
        "trace",
        "correlation",
        [new AuditSubjectRecord(subjectType, "507f1f77bcf86cd799439014", "lab", null, null)],
        actor ?? new UserAuditActorRecord("admin-1", "admin@example.test"),
        ImmutableList<AuditChangeRecord>.Empty,
        null);
}
