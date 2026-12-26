// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.WebServices.Domain;
using Pole.Features.WebServices.Migrations;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.WebServices;

[Collection(IntegrationTestCollection.Global2)]
public sealed class WebServiceReadScopeIndexTests(
    MongoReplicaSetFixture fixture
) : MongoIntegrationTestBase(fixture)
{
    private const string IndexName = "IX_WebServices_Tenant_Group_Name";

    public static TheoryData<string> Scopes => ["all", "selected", "one", "empty"];

    [Theory]
    [MemberData(nameof(Scopes))]
    public async Task Scoped_pages_and_totals_use_the_read_scope_index(string kind)
    {
        await new TechnicalIdentityMigration().Up(Database);
        await new WebServiceReadScopeIndexMigration().Up(Database);
        var groups = Enumerable.Range(0, 4).Select(_ => ObjectId.GenerateNewId().ToString()).ToArray();
        var tenant = ObjectId.GenerateNewId().ToString();
        var services = new List<WebService>();
        foreach (var owner in new[] { tenant, ObjectId.GenerateNewId().ToString() })
            for (var index = 0; index < 200; index++)
                services.Add(Data.SeedWebService(groups[index % groups.Length], owner, $"svc-{index:D3}"));
        await Database.WebServices().InsertManyAsync(services);
        var scope = kind switch
        {
            "all" => TenantReadScope.AllGroups(tenant),
            "selected" => TenantReadScope.SelectedGroups(tenant, groups[..2]),
            "one" => TenantReadScope.AllGroups(tenant).Narrow(groups[3]),
            _ => TenantReadScope.SelectedGroups(tenant, []),
        };
        var filter = Builders<WebService>.Filter
            .ForReadScope(scope)
            .Render(
                new RenderArgs<WebService>(
                    BsonSerializer.LookupSerializer<WebService>(),
                    BsonSerializer.SerializerRegistry));

        var find = await ExplainAsync(
            new BsonDocument
            {
                ["find"] = "WebServices",
                ["filter"] = filter,
                ["sort"] = new BsonDocument { ["Name"] = 1, ["_id"] = 1 },
                ["skip"] = 20,
                ["limit"] = 20,
            });
        var count = await ExplainAsync(new BsonDocument { ["count"] = "WebServices", ["query"] = filter });

        foreach (var plan in new[] { find, count })
        {
            var winning = plan["queryPlanner"]["winningPlan"].ToJson();
            Assert.Contains(IndexName, winning);
            Assert.DoesNotContain("COLLSCAN", winning);
        }

        Assert.Equal(0, count["executionStats"]["totalDocsExamined"].ToInt64());
        Assert.True(find["executionStats"]["totalDocsExamined"].ToInt64() <= 20, find["executionStats"].ToJson());
    }

    private Task<BsonDocument> ExplainAsync(BsonDocument command) => Database.RunCommandAsync<BsonDocument>(
        new BsonDocument { ["explain"] = command, ["verbosity"] = "executionStats" });
}
