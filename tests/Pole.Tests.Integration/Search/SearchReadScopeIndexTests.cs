// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Search.Application.Common;
using Pole.Features.Search.Application.Mongo;
using Pole.Features.Search.Contracts;
using Pole.Features.Search.Domain;
using Pole.Features.Search.Migrations;
using Pole.Migrations;
using Pole.Tests.Integration.Infrastructure;
using Pole.Workloads;
using Xunit;

namespace Pole.Tests.Integration.Search;

/// <summary>
///     The query plan of read-scoped search on representative data: four tenants, five types, ten groups and ungrouped
///     documents. The scan stays within the tenant's matching keys, and type and group are checked in the index, so
///     only visible documents are fetched.
/// </summary>
[Collection(IntegrationTestCollection.Global)]
public sealed class SearchReadScopeIndexTests(
    MongoReplicaSetFixture fixture
) : MongoIntegrationTestBase(fixture)
{
    private static readonly string[] Words =
        ["orders", "billing", "users", "catalog", "payments", "search", "auth", "cart"];

    public static TheoryData<string, string> Scopes =>
        new()
        {
            { "orders", "all" },
            { "orders", "selected" },
            { "orders", "mixed" },
            { "orders", "one-type" },
            { "orders", "empty" },
            { "orders-type1-1-", "selected" },
        };

    [Theory]
    [MemberData(nameof(Scopes))]
    public async Task Scoped_search_fetches_only_visible_documents_through_the_read_scope_index(
        string query,
        string kind)
    {
        await ((IMigration)new SearchDocumentIndexesMigration()).Up(Database, CancellationToken.None);
        await ((IMigration)new SearchReadScopeIndexMigration()).Up(Database, CancellationToken.None);
        var types = Enumerable.Range(0, 5)
            .Select(index => new SearchSourceType(
                ResourceTypeId.Create($"pole/type-{index}"),
                $"Type{index}",
                index,
                "pole/type.read"))
            .ToArray();
        var tenants = Enumerable.Range(0, 4).Select(_ => ObjectId.GenerateNewId().ToString()).ToArray();
        var groups = Enumerable.Range(0, 10).Select(_ => ObjectId.GenerateNewId().ToString()).ToArray();
        var documents = new List<SearchSourceDocument>();
        foreach (var tenant in tenants)
        foreach (var type in types)
        {
            for (var group = 0; group < groups.Length; group++)
            for (var index = 0; index < 40; index++)
                documents.Add(
                    Document(
                        tenant,
                        type,
                        $"{Words[index % 8]}-{type.ApiName.ToLowerInvariant()}-{group}-{index}",
                        groups[group]));
            for (var index = 0; index < 8; index++)
                documents.Add(
                    Document(tenant, type, $"{Words[index]}-{type.ApiName.ToLowerInvariant()}-ungrouped", null));
        }

        await Database.GetCollection<SearchSourceDocument>("SearchSourceDocuments").InsertManyAsync(documents);
        var all = TenantReadScope.AllGroups(tenants[0]);
        var selected = TenantReadScope.SelectedGroups(tenants[0], groups[..2]);
        var scopes = kind switch
        {
            "all" => types.Select(type => new SearchTypeScope(type, all)),
            "selected" => types.Select(type => new SearchTypeScope(type, selected)),
            "mixed" => types.Select((type, index) => new SearchTypeScope(type, index % 2 == 0 ? all : selected)),
            "one-type" => [new SearchTypeScope(types[1], selected)],
            _ => types.Select(type => new SearchTypeScope(type, TenantReadScope.SelectedGroups(tenants[0], []))),
        };
        var filter = SearchProjectionFilters
            .sourceMatch(new SearchQuery(query, tenants[0], 1, 20, ListModule.OfSeq(scopes)))
            .Render(
                new RenderArgs<SearchSourceDocument>(
                    BsonSerializer.LookupSerializer<SearchSourceDocument>(),
                    BsonSerializer.SerializerRegistry));

        var explain = await Database.RunCommandAsync<BsonDocument>(
            new BsonDocument
            {
                ["explain"] = new BsonDocument
                {
                    ["aggregate"] = "SearchSourceDocuments",
                    ["pipeline"] = new BsonArray
                    {
                        new BsonDocument("$match", filter),
                        new BsonDocument("$count", "value"),
                    },
                    ["cursor"] = new BsonDocument(),
                },
                ["verbosity"] = "executionStats",
            });

        var cursor = explain.Contains("queryPlanner")
            ? explain
            : explain["stages"]
                .AsBsonArray
                .Select(stage => stage.AsBsonDocument)
                .First(stage => stage.Contains("$cursor"))["$cursor"].AsBsonDocument;
        var winning = cursor["queryPlanner"]["winningPlan"].ToJson();
        var stats = cursor["executionStats"].AsBsonDocument;
        Assert.DoesNotContain("COLLSCAN", winning);
        Assert.Equal(stats["nReturned"].ToInt64(), stats["totalDocsExamined"].ToInt64());
        if (kind == "empty")
            Assert.Equal(0, stats["totalKeysExamined"].ToInt64());
        else
            Assert.Contains(SearchReadScopeIndexMigration.IndexName, winning);
    }

    private static SearchSourceDocument Document(
        string tenant,
        SearchSourceType type,
        string name,
        string? group) => new(
        ObjectId.GenerateNewId().ToString(),
        type.ResourceTypeId.Value,
        type.ApiName,
        type.SortOrder,
        tenant,
        ObjectId.GenerateNewId().ToString(),
        name,
        group is null ? FSharpOption<string>.None : FSharpOption<string>.Some(group),
        group is null ? FSharpOption<string>.None : FSharpOption<string>.Some("group"),
        [
            new SearchSourceKey(name, 100000),
            .. name.Split('-').Distinct().Select(part => new SearchSourceKey(part, 50000)),
        ],
        FSharpOption<SearchOperationalStatus>.None);
}
