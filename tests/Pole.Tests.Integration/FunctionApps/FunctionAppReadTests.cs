// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.FunctionApps;

[Collection(IntegrationTestCollection.Tenant2)]
public sealed class FunctionAppReadTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    private static readonly FunctionHandlerSpec Http = new(
        "orders",
        1,
        new HttpFunctionTriggerSpec("", "orders", ["POST"], FunctionExposure.Public));

    private static readonly FunctionHandlerSpec Timer = new(
        "report",
        1,
        new TimerFunctionTriggerSpec(
            "",
            "0 3 * * *",
            "UTC",
            TimerConcurrencyPolicy.Forbid,
            TimerMisfirePolicy.Skip,
            1,
            new FunctionRetryPolicy(1, [])));

    [Fact]
    public async Task Details_return_the_public_address_of_the_app()
    {
        var app = await PrepareAsync("address");

        Assert.Equal(
            $"https://functions.example.test/functions/{app.FunctionRoute}",
            (await DetailsAsync(app)).GetProperty("publicUrl").GetString());
    }

    [Fact]
    public async Task Handler_counts_describe_the_active_revision_or_the_newest_one()
    {
        var prepared = await PrepareAsync("prepared");
        var live = await PrepareAsync("live");
        await AddRevisionsAsync(live, activeNumber: 1, [Http, Timer, Timer], [Http]);
        var failed = await PrepareAsync("failed");
        await AddRevisionsAsync(failed, activeNumber: null, [Http], [Timer, Timer]);

        using var response = await Client.GetAsync("/api/v1/function-apps?pageNumber=1&pageSize=100");
        response.EnsureSuccessStatusCode();
        var items = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items")
            .EnumerateArray()
            .ToDictionary(item => item.GetProperty("id").GetString()!, Counts);

        FunctionHandlerCountsDto? none = null;
        foreach (var (app, expected) in new[]
                 {
                     (prepared, none),
                     (live, new FunctionHandlerCountsDto(1, true, 1, 2)),
                     (failed, new FunctionHandlerCountsDto(2, false, 0, 2)),
                 })
        {
            Assert.Equal(expected, items[app.Id]);
            Assert.Equal(expected, Counts((await DetailsAsync(app)).GetProperty("functionApp")));
        }
    }

    protected override void ConfigureTestServices(IServiceCollection services) =>
        services.Configure<FunctionPublicAddressOptions>(options =>
            options.PublicUrl = "https://functions.example.test/");

    private static FunctionHandlerCountsDto? Counts(JsonElement app) => app.GetProperty("handlerCounts")
        .Deserialize<FunctionHandlerCountsDto>(JsonSerializerOptions.Web);

    private async Task<JsonElement> DetailsAsync(FunctionApp app)
    {
        using var response = await Client.GetAsync($"/api/v1/function-apps/{app.Id}");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<FunctionApp> PrepareAsync(string name)
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup(name));
        return await Fixture.Database.InsertPreparedFunctionAppAsync(
            Data.TenantId,
            group.Id,
            $"{name}-{ObjectId.GenerateNewId()}");
    }

    private async Task AddRevisionsAsync(
        FunctionApp app,
        int? activeNumber,
        params ImmutableList<FunctionHandlerSpec>[] handlers)
    {
        var now = DateTimeOffset.UtcNow;
        var revisions = handlers.Select((items, index) =>
            {
                var revision = FunctionRevision.CreateProvisioning(
                    ObjectId.GenerateNewId().ToString(),
                    app.TenantId,
                    app.Id,
                    index + 1,
                    Spec(items),
                    now);
                return index + 1 == activeNumber
                    ? revision.MarkReady(now).Activate()
                    : revision.Fail(new FunctionRevisionFailure("activation", "It did not start.", Reason: null));
            })
            .ToArray();
        await Fixture.Database.GetCollection<FunctionRevision>("FunctionRevisions").InsertManyAsync(revisions);
        await Fixture.Database
            .FunctionApps()
            .UpdateOneAsync(
                item => item.Id == app.Id,
                Builders<FunctionApp>.Update
                    .Set(item => item.NextRevisionNumber, revisions.Length + 1)
                    .Set(
                        item => item.ActiveRevisionId,
                        revisions.SingleOrDefault(revision => revision.RevisionNumber == activeNumber)?.Id));
    }

    private static FunctionRevisionSpec Spec(ImmutableList<FunctionHandlerSpec> handlers) => new(
        new FunctionImage("registry.example", "team/functions", "v1", Digest: null, PullSecretName: null),
        "1.0",
        new FunctionConfiguration(
            ImmutableDictionary<string, string>.Empty,
            ImmutableDictionary<string, FunctionSecretReference>.Empty),
        new FunctionResources(new FunctionResourceValues(100, 128), new FunctionResourceValues(500, 512)),
        new FunctionScalingPolicy(0, 5, 4, 8, 60, 30),
        handlers,
        InternetAccess: false);
}
