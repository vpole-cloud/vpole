// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Pole.Features.SourceBuilds.Application.Mongo;
using Pole.Features.SourceBuilds.Contracts;
using Pole.Features.SourceBuilds.Domain;
using Pole.Features.SourceBuilds.Migrations;
using Pole.Features.WebServices.Application.Mongo;
using Pole.Features.WebServices.Domain;
using Pole.Features.WebServices.Migrations;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.WebServices;

/// <summary>No page of the changes reads more of either history than it needs, however long the history is.</summary>
[Collection(IntegrationTestCollection.Global)]
public sealed class WebServiceChangesIndexTests(
    MongoReplicaSetFixture fixture
) : MongoIntegrationTestBase(fixture)
{
    private const int Limit = 21;

    [Fact]
    public async Task Builds_are_read_from_any_position_through_their_index()
    {
        await new SourceBuildMigration().Up(Fixture.Database);
        await new SourceBuildJobHistoryIndexMigration().Up(Fixture.Database);
        var request = new WebServiceSourceBuildsRequest(NewId(), NewId(), NewId());
        var start = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var jobs = new[] { request.WebServiceId, NewId() }.SelectMany(serviceId => Enumerable.Range(0, 500)
                .Select(index => SourceBuildJobFactory.CreateManual(
                    request.TenantId,
                    request.ResourceGroupId,
                    NewId(),
                    NewId(),
                    serviceId,
                    "main",
                    "abc123",
                    new SourceBuildInputVersion(1, 1, 1),
                    new SourceBuildRecipe("FROM scratch"),
                    "user",
                    null,
                    new SourceBuildJobFactory.CreateOptions(NewId(), start.AddMinutes(index / 2)))))
            .ToArray();
        await Fixture.Database.GetCollection<SourceBuildJob>("SourceBuildJobs").InsertManyAsync(jobs);
        var middle = jobs[250];

        foreach (var position in new[] { null, new SourceBuildPosition(middle.CreatedAtUtc, middle.Id) })
        {
            var stats = await ExplainAsync(
                "SourceBuildJobs",
                SourceBuildJobFilters.OlderThan(request, position),
                new BsonDocument { ["CreatedAtUtc"] = -1, ["_id"] = -1 });
            Assert.Contains(SourceBuildJobHistoryIndexMigration.IndexName, stats.Plan);
            Assert.DoesNotContain("\"SORT\"", stats.Plan);
            Assert.Equal(Limit, stats.Returned);
            Assert.InRange(stats.Docs, Limit, Limit + 2);
        }

        using var indexes = await Fixture.Database.GetCollection<BsonDocument>("SourceBuildJobs").Indexes.ListAsync();
        Assert.DoesNotContain(
            "IX_SourceBuildJobs_Tenant_WebService_CreatedAt",
            (await indexes.ToListAsync()).Select(index => index["name"].AsString));
    }

    [Fact]
    public async Task Releases_are_read_by_revision_and_found_by_build_through_their_indexes()
    {
        await new WebServiceReleaseHistoryMigration().Up(Fixture.Database);
        await new WebServiceReleaseSchemaValidationMigration().Up(Fixture.Database);
        await new WebServiceSingleDeploymentReleaseSchemaMigration().Up(Fixture.Database);
        await new WebServiceReleaseChangesMigration().Up(Fixture.Database);
        var (tenantId, serviceId) = (NewId(), NewId());
        var spec = Data.SeedWebService(NewId()).Spec;
        var builds = Enumerable.Range(0, 500).Select(_ => NewId()).ToArray();
        await Fixture.Database
            .WebServiceReleases()
            .InsertManyAsync(
                builds.Select((buildId, index) => WebServiceReleaseFactory.CreatePending(
                    tenantId,
                    serviceId,
                    index + 1,
                    WebServiceReleaseAction.SourceBuild,
                    null,
                    null,
                    spec,
                    new WebServiceReleaseDeployment(
                        NewId(),
                        NewId(),
                        index + 1,
                        1,
                        WebServiceReleaseDeploymentOutcome.Pending,
                        null,
                        null,
                        null),
                    null,
                    null,
                    new WebServiceReleaseFactory.CreateOptions(NewId(), DateTime.UtcNow),
                    WebServiceExposure.Create(),
                    new SourceBuildReleaseProvenance(buildId, NewId(), "abc123", "sha256:digest", null, "app:1"))));

        var page = await ExplainAsync(
            "WebServiceReleases",
            WebServiceReleaseFilters.OlderThan(tenantId, serviceId, 250),
            new BsonDocument("ResourceRevision", -1));
        Assert.DoesNotContain("COLLSCAN", page.Plan);
        Assert.DoesNotContain("\"SORT\"", page.Plan);
        Assert.Equal((Limit, Limit), (page.Returned, page.Docs));

        var linked = await ExplainAsync(
            "WebServiceReleases",
            WebServiceReleaseFilters.FromBuilds(tenantId, serviceId, builds[..Limit]),
            null);
        Assert.Contains(WebServiceReleaseChangesMigration.BuildIndexName, linked.Plan);
        Assert.Equal((Limit, Limit), (linked.Returned, linked.Docs));

        var one = await ExplainAsync(
            "WebServiceReleases",
            WebServiceReleaseFilters.ByChange(tenantId, serviceId, builds[7]),
            null);
        Assert.Contains(WebServiceReleaseChangesMigration.BuildIndexName, one.Plan);
        Assert.Equal((1, 1), (one.Returned, one.Docs));
    }

    private async Task<(string Plan, long Returned, long Docs)> ExplainAsync<TDocument>(
        string collection,
        FilterDefinition<TDocument> filter,
        BsonDocument? sort)
    {
        var find = new BsonDocument
        {
            ["find"] = collection,
            ["filter"] = filter.Render(
                new RenderArgs<TDocument>(
                    BsonSerializer.LookupSerializer<TDocument>(),
                    BsonSerializer.SerializerRegistry)),
            ["limit"] = Limit,
        };
        if (sort is not null)
            find["sort"] = sort;
        var explained = await Fixture.Database.RunCommandAsync<BsonDocument>(
            new BsonDocument { ["explain"] = find, ["verbosity"] = "executionStats" });
        var stats = explained["executionStats"].AsBsonDocument;
        return (explained["queryPlanner"]["winningPlan"].ToJson(), stats["nReturned"].ToInt64(),
            stats["totalDocsExamined"].ToInt64());
    }

    private static string NewId() => ObjectId.GenerateNewId().ToString();
}
