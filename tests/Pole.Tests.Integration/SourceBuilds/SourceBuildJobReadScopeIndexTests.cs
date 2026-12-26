// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.SourceBuilds.Application.Execution;
using Pole.Features.SourceBuilds.Application.Mongo;
using Pole.Features.SourceBuilds.Domain;
using Pole.Features.SourceBuilds.Migrations;
using Pole.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Pole.Tests.Integration.SourceBuilds;

/// <summary>
///     The query plan of the read-scoped build history on representative data: four tenants with ten groups of 100
///     jobs each. A caller who sees some groups reads each group newest first through the group index, fetches only
///     the jobs of the page and counts the total from index keys alone.
/// </summary>
[Collection(IntegrationTestCollection.Global)]
public sealed class SourceBuildJobReadScopeIndexTests(
    MongoReplicaSetFixture fixture,
    ITestOutputHelper output
) : MongoIntegrationTestBase(fixture)
{
    private const int PageSize = 20;

    [Theory]
    [InlineData("all")]
    [InlineData("two")]
    [InlineData("one")]
    public async Task Scoped_history_pages_fetch_only_the_jobs_they_return(string kind)
    {
        await new SourceBuildMigration().Up(Fixture.Database);
        await new SourceBuildJobReadScopeIndexMigration().Up(Fixture.Database);
        var tenants = Enumerable.Range(0, 4).Select(_ => ObjectId.GenerateNewId().ToString()).ToArray();
        var groups = Enumerable.Range(0, 10).Select(_ => ObjectId.GenerateNewId().ToString()).ToArray();
        var start = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var jobs = new List<SourceBuildJob>();
        foreach (var tenant in tenants)
            for (var index = 0; index < 1000; index++)
                jobs.Add(
                    SourceBuildJobFactory.CreateManual(
                        tenant,
                        groups[index % groups.Length],
                        ObjectId.GenerateNewId().ToString(),
                        ObjectId.GenerateNewId().ToString(),
                        ObjectId.GenerateNewId().ToString(),
                        "main",
                        "abc123",
                        new SourceBuildInputVersion(1, 1, 1),
                        new SourceBuildRecipe("FROM scratch"),
                        "user",
                        null,
                        new SourceBuildJobFactory.CreateOptions(
                            ObjectId.GenerateNewId().ToString(),
                            start.AddMinutes(index))));
        await Fixture.Database.GetCollection<SourceBuildJob>("SourceBuildJobs").InsertManyAsync(jobs);
        var scope = kind switch
        {
            "all" => TenantReadScope.AllGroups(tenants[0]),
            "two" => TenantReadScope.SelectedGroups(tenants[0], groups[..2]),
            _ => TenantReadScope.SelectedGroups(tenants[0], groups[..1]),
        };

        foreach (var pageNumber in new[] { 1, 3 })
        {
            var stats = await ExplainAsync(new SourceBuildJobListQuery(scope, null, null, pageNumber, PageSize));
            output.WriteLine(
                $"{kind} page {pageNumber}: returned {stats.Returned}, keys {stats.Keys}, docs {stats.Docs}; " +
                $"count keys {stats.CountKeys}, docs {stats.CountDocs}: {stats.Plan}");
            Assert.DoesNotContain("COLLSCAN", stats.Plan);
            Assert.Equal(PageSize, stats.Returned);
            // Every scope fetches only the jobs of its page and counts its total without fetching a job.
            Assert.Equal(stats.Returned, stats.Docs);
            Assert.Equal(0, stats.CountDocs);
            if (kind == "all")
                continue;
            Assert.Contains(SourceBuildJobReadScopeIndexMigration.IndexName, stats.Plan);
            // A selected-groups page reads only the keys of the pages up to its own, plus one per merged group.
            Assert.True(
                stats.Keys <= pageNumber * PageSize + scope.Groups switch
                {
                    SelectedResourceGroups selected => selected.Ids.Count,
                    _ => 0,
                },
                $"{stats.Keys} keys");
        }
    }

    private async Task<(string Plan, long Returned, long Keys, long Docs, long CountKeys, long CountDocs)> ExplainAsync(
        SourceBuildJobListQuery query)
    {
        var filter = SourceBuildJobFilters.ForList(query)
            .Render(
                new RenderArgs<SourceBuildJob>(
                    BsonSerializer.LookupSerializer<SourceBuildJob>(),
                    BsonSerializer.SerializerRegistry));
        var find = await Fixture.Database.RunCommandAsync<BsonDocument>(
            new BsonDocument
            {
                ["explain"] = new BsonDocument
                {
                    ["find"] = "SourceBuildJobs",
                    ["filter"] = filter,
                    ["sort"] = new BsonDocument { ["CreatedAtUtc"] = -1 },
                    ["skip"] = (query.PageNumber - 1) * query.PageSize,
                    ["limit"] = query.PageSize,
                },
                ["verbosity"] = "executionStats",
            });
        var count = await Fixture.Database.RunCommandAsync<BsonDocument>(
            new BsonDocument
            {
                ["explain"] = new BsonDocument { ["count"] = "SourceBuildJobs", ["query"] = filter },
                ["verbosity"] = "executionStats",
            });
        var stats = find["executionStats"].AsBsonDocument;
        var countStats = count["executionStats"].AsBsonDocument;
        return (find["queryPlanner"]["winningPlan"].ToJson(), stats["nReturned"].ToInt64(),
            stats["totalKeysExamined"].ToInt64(), stats["totalDocsExamined"].ToInt64(),
            countStats["totalKeysExamined"].ToInt64(), countStats["totalDocsExamined"].ToInt64());
    }
}
