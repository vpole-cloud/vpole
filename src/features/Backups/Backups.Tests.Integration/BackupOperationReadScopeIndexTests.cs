// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Pole.Features.Backups.Application.Mongo;
using Pole.Features.Backups.Application.Operations;
using Pole.Features.Backups.Domain;
using Pole.Features.Backups.Migrations;
using Pole.Features.Core.Multitenancy;
using Pole.Migrations;
using Pole.Testing;
using Xunit;
using Xunit.Abstractions;

namespace Pole.Features.Backups.Tests.Integration;

/// <summary>
///     The query plan of the read-scoped operation history on representative data: four tenants with ten groups of
///     100 operations each. Every scope reads its page in order through an index and fetches only what it returns,
///     plus the cursor's own operation on a later page.
/// </summary>
[Collection("backup-mongo")]
public sealed class BackupOperationReadScopeIndexTests(
    MongoReplicaSetFixture mongo,
    ITestOutputHelper output
) : IAsyncLifetime
{
    private const int PageSize = 50;

    public Task InitializeAsync() => mongo.ResetDatabaseAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData("all")]
    [InlineData("two")]
    [InlineData("one")]
    public async Task Scoped_history_pages_fetch_only_the_operations_they_return(string kind)
    {
        await ((IMigration)new BackupsIndexesMigration()).Up(mongo.Database, CancellationToken.None);
        await ((IMigration)new BackupOperationReadScopeIndexMigration()).Up(mongo.Database, CancellationToken.None);
        var tenants = Enumerable.Range(0, 4).Select(_ => ObjectId.GenerateNewId().ToString()).ToArray();
        var groups = Enumerable.Range(0, 10).Select(_ => ObjectId.GenerateNewId().ToString()).ToArray();
        var origin = new BackupExecutionOrigin("trace", "correlation");
        var start = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var operations = new List<BackupOperation>();
        foreach (var tenant in tenants)
            for (var index = 0; index < 1000; index++)
                operations.Add(
                    BackupOperation.RequestCopy(
                        ObjectId.GenerateNewId().ToString(),
                        tenant,
                        groups[index % groups.Length],
                        $"key-{index}",
                        "policy",
                        "archive",
                        start.AddMinutes(index),
                        origin));
        var collection = mongo.Database.GetCollection<BackupOperation>("BackupOperations");
        await collection.InsertManyAsync(operations);
        var scope = kind switch
        {
            "all" => TenantReadScope.AllGroups(tenants[0]),
            "two" => TenantReadScope.SelectedGroups(tenants[0], groups[..2]),
            _ => TenantReadScope.SelectedGroups(tenants[0], groups[..1]),
        };
        var first = new BackupOperationHistoryQuery(scope, null, PageSize);
        var page = await new LoadBackupOperationHistory(collection).LoadAsync(first, default);
        BackupOperationCursor? after = BackupOperationCursor.TryParse(page.NextCursor, out var cursor) ? cursor : null;
        Assert.NotNull(after);

        foreach (var query in new[] { first, first with { After = after } })
        {
            var stats = await ExplainAsync(query);
            output.WriteLine(
                $"{kind} after={query.After is not null}: returned {stats.Returned}, keys {stats.Keys}, " +
                $"docs {stats.Docs}: {stats.Plan}");
            Assert.DoesNotContain("COLLSCAN", stats.Plan);
            Assert.Contains(
                kind == "all" ? "IX_BackupOperations_Tenant_Created" : BackupOperationReadScopeIndexMigration.IndexName,
                stats.Plan);
            // A later page also fetches the cursor's own operation, which shares its creation time.
            Assert.Equal(stats.Returned + (query.After is null ? 0 : 1), stats.Docs);
        }
    }

    private async Task<(string Plan, long Returned, long Keys, long Docs)> ExplainAsync(
        BackupOperationHistoryQuery query)
    {
        var filter = BackupHistoryFilters.Page(query)
            .Render(
                new RenderArgs<BackupOperation>(
                    BsonSerializer.LookupSerializer<BackupOperation>(),
                    BsonSerializer.SerializerRegistry));
        var explain = await mongo.Database.RunCommandAsync<BsonDocument>(
            new BsonDocument
            {
                ["explain"] = new BsonDocument
                {
                    ["find"] = "BackupOperations",
                    ["filter"] = filter,
                    ["sort"] = new BsonDocument { ["CreatedAt"] = -1, ["_id"] = -1 },
                    ["limit"] = query.PageSize + 1,
                },
                ["verbosity"] = "executionStats",
            });
        var stats = explain["executionStats"].AsBsonDocument;
        return (explain["queryPlanner"]["winningPlan"].ToJson(), stats["nReturned"].ToInt64(),
            stats["totalKeysExamined"].ToInt64(), stats["totalDocsExamined"].ToInt64());
    }
}
