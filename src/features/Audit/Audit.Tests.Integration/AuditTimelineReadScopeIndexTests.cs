// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Audit.Application.Mongo;
using Pole.Features.Audit.Application.Reads;
using Pole.Features.Audit.Domain;
using Pole.Features.Audit.Migrations;
using Pole.Features.Core.Multitenancy;
using Xunit;
using Xunit.Abstractions;

namespace Pole.Features.Audit.Tests.Integration;

[Collection(nameof(AuditMongoCollection))]
public sealed class AuditTimelineReadScopeIndexTests(
    AuditMongoFixture fixture,
    ITestOutputHelper output
) : IAsyncLifetime
{
    private const string TenantId = "507f1f77bcf86cd799439011";
    private const string ResourceType = "pole/test-resource";
    private static readonly DateTime Now = DateTime.UtcNow;

    public Task InitializeAsync() => fixture.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>
    ///     Ten resources in ten groups with 200 records each, every record also naming the next resource. A visible
    ///     timeline reads only the page it returns. A hidden one returns nothing after reading that resource's records
    ///     (400 here): every record of a resource stores the same group, so a group key in the index would only spare
    ///     requests for resources the reader cannot see, at the cost of another multikey index on every record.
    /// </summary>
    [Theory]
    [InlineData("all")]
    [InlineData("visible")]
    [InlineData("hidden")]
    public async Task Scoped_timelines_read_through_the_timeline_index(string kind)
    {
        var groups = Enumerable.Range(0, 10).Select(_ => ObjectId.GenerateNewId().ToString()).ToArray();
        var resources = Enumerable.Range(0, 10).Select(_ => ObjectId.GenerateNewId().ToString()).ToArray();
        var records = new List<TenantAuditRecord>();
        for (var resource = 0; resource < resources.Length; resource++)
        for (var index = 0; index < 200; index++)
            records.Add(
                Record(
                    Now.AddMinutes(-index * 10 - resource),
                    [
                        new AuditSubjectRecord(ResourceType, resources[resource], "r", groups[resource], null),
                        new AuditSubjectRecord(
                            ResourceType,
                            resources[(resource + 1) % resources.Length],
                            "related",
                            groups[(resource + 1) % groups.Length],
                            null),
                    ]));
        await fixture.Records.InsertManyAsync(records);
        var scope = kind switch
        {
            "all" => TenantReadScope.AllGroups(TenantId),
            "visible" => TenantReadScope.SelectedGroups(TenantId, groups[..2]),
            _ => TenantReadScope.SelectedGroups(TenantId, groups[2..4]),
        };
        var first = new AuditRecordPageQuery(
            scope,
            new ResourceTimelineSelection(ResourceType, resources[0]),
            true,
            null,
            50);
        var later = first with
        {
            After = new AuditRecordCursor(Now.AddMinutes(-500), ObjectId.GenerateNewId().ToString()),
        };

        foreach (var query in new[] { first, later })
        {
            var (plan, returned, keys, docs) = await ExplainAsync(query);
            output.WriteLine($"{kind} after={query.After is not null}: returned {returned}, keys {keys}, docs {docs}");
            Assert.Contains(TenantAuditRecordIndexesMigration.ResourceTimelineIndexName, plan);
            Assert.DoesNotContain("\"SORT\"", plan);
            if (kind == "hidden")
            {
                Assert.Equal(0, returned);
                Assert.True(docs <= 400, $"{docs} documents read for a hidden timeline.");
            }
            else
            {
                Assert.Equal(51, returned);
                Assert.Equal(returned, docs);
            }
        }
    }

    private async Task<(string Plan, long Returned, long Keys, long Docs)> ExplainAsync(AuditRecordPageQuery query)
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
                ["verbosity"] = "executionStats",
            });
        var stats = explain["executionStats"].AsBsonDocument;
        return (explain["queryPlanner"]["winningPlan"].ToJson(), stats["nReturned"].ToInt64(),
            stats["totalKeysExamined"].ToInt64(), stats["totalDocsExamined"].ToInt64());
    }

    private static TenantAuditRecord Record(DateTime occurredAtUtc, ImmutableList<AuditSubjectRecord> subjects)
    {
        var occurred = new DateTime(
            occurredAtUtc.Ticks - occurredAtUtc.Ticks % TimeSpan.TicksPerMillisecond,
            DateTimeKind.Utc);
        return new TenantAuditRecord(
            ObjectId.GenerateNewId().ToString(),
            TenantId,
            AuditMongoFixture.ActionId,
            occurred,
            Now.AddDays(30),
            "trace",
            "correlation",
            subjects,
            new UserAuditActorRecord("user-1", "user@example.test"),
            AuditRecordVisibility.ResourceReaders,
            ImmutableList<AuditChangeRecord>.Empty,
            null);
    }
}
