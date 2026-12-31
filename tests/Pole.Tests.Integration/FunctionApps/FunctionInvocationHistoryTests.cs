// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Migrations;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.FunctionApps;

[Collection(IntegrationTestCollection.Global2)]
public sealed class FunctionInvocationHistoryTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture)
{
    private static readonly FunctionInvocationError Error = FunctionInvocationError.Create(
        "failed",
        "Failed.",
        retryable: true);

    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private BsonDocument? _find;
    private MongoClient? _recordingClient;

    private IMongoCollection<FunctionInvocation> Invocations => Fixture.DbContext.FunctionInvocations;

    [Fact]
    public async Task Filter_finds_a_failure_behind_more_newer_runs_than_the_list_returns()
    {
        var app = await CreateAppAsync("cleanup");
        var failed = Failed(app, minutesAgo: 1_000);
        var succeeded = Enumerable.Range(1, 201).Select(minutesAgo => Succeeded(app, minutesAgo)).ToArray();
        await Invocations.InsertManyAsync([failed, .. succeeded]);

        Assert.Equal([failed.Id], await ListAsync(app, "?take=200&failedOnly=true"));
        var newest = succeeded.Take(200).Select(invocation => invocation.Id).ToArray();
        Assert.Equal(newest, await ListAsync(app, "?take=200"));
        Assert.Equal(newest, await ListAsync(app, "?take=200&failedOnly=false"));
    }

    [Fact]
    public async Task Filter_returns_only_final_failures_of_the_requested_app_and_tenant()
    {
        var app = await CreateAppAsync("cleanup");
        var other = await CreateAppAsync("reports");
        FunctionInvocation[] failed = [Failed(app, 2), Failed(app, 4), Failed(app, 6)];
        await Invocations.InsertManyAsync(
        [
            .. failed.Reverse(),
            Pending(app, 1),
            Succeeded(app, 3),
            RetryScheduled(app, 5),
            Failed(app, 7).RetryManually(_now),
            Pending(app, 8).Skip(Error, _now),
            Failed(other, 1),
            Failed(app, 1) with { Id = "other-tenant", TenantId = ObjectId.GenerateNewId().ToString() },
        ]);

        Assert.Equal(failed.Select(run => run.Id), await ListAsync(app, "?take=200&failedOnly=true"));
        Assert.Equal(failed.Take(2).Select(run => run.Id), await ListAsync(app, "?take=2&failedOnly=true"));
        Assert.Equal(8, (await ListAsync(app, "?take=200")).Length);
    }

    [Fact]
    public async Task Expired_run_that_is_not_removed_yet_is_in_the_filter_as_in_the_list()
    {
        // MongoDB may remove expired runs at any moment, so this test switches that off in its own database.
        await Invocations.Indexes.DropOneAsync(FunctionInvocationExpiryMigration.ExpiryIndexName);
        var app = await CreateAppAsync("cleanup");
        var expired = Failed(app, minutesAgo: 8 * 24 * 60);
        Assert.True(expired.ExpiresAtUtc < _now.UtcDateTime);
        await Invocations.InsertOneAsync(expired);

        Assert.Equal([expired.Id], await ListAsync(app, "?take=200"));
        Assert.Equal([expired.Id], await ListAsync(app, "?take=200&failedOnly=true"));
    }

    [Theory]
    [InlineData("?take=10&failedOnly=maybe")]
    [InlineData("?take=10&failedOnly=")]
    [InlineData("?take=201&failedOnly=true")]
    public async Task Invalid_queries_are_rejected(string query)
    {
        var app = await CreateAppAsync("cleanup");

        using var response = await Client.GetAsync(Uri(app, query));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Newest_runs_are_read_without_loading_and_sorting_the_whole_history(bool failedOnly)
    {
        var app = await CreateAppAsync("cleanup");
        await Invocations.InsertManyAsync(Enumerable.Range(1, 2_000).Select(minutesAgo => Failed(app, minutesAgo)));

        var ids = await ListAsync(app, $"?take=20&failedOnly={failedOnly}");

        Assert.Equal(20, ids.Length);
        var command = new BsonDocument(
            _find!.Where(element => element.Name is "find" or "filter" or "sort" or "limit"));
        var explained = await Fixture.Database.RunCommandAsync<BsonDocument>(
            new BsonDocument { ["explain"] = command, ["verbosity"] = "executionStats" });
        Assert.DoesNotContain("\"SORT\"", explained["queryPlanner"]["winningPlan"].ToJson());
        Assert.InRange(explained["executionStats"]["totalDocsExamined"].ToInt32(), 20, 40);
    }

    [Theory]
    [InlineData("ImagePullBackOff")]
    [InlineData(null)]
    public async Task Run_says_why_the_function_did_not_start(string? reason)
    {
        var app = await CreateAppAsync("cleanup");
        var failed = Failed(app, minutesAgo: 5);
        await Invocations.InsertOneAsync(failed with { Error = failed.Error! with { Reason = reason } });

        var listed = Assert.Single((await Client.GetFromJsonAsync<JsonElement[]>(Uri(app, "?take=200")))!);

        // A missing property would leave the console without an answer, so null is sent too.
        Assert.Equal(reason, listed.GetProperty("error").GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Accepted_retry_names_the_next_attempt_and_leaves_the_filter()
    {
        var app = await CreateAppAsync("cleanup");
        await ActivateAsync(app, "revision-1");
        var failed = Failed(app, minutesAgo: 5);
        await Invocations.InsertOneAsync(failed);

        using var response = await RetryAsync(app, failed.Id);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(failed.Id, body.GetProperty("invocationId").GetString());
        Assert.Equal(2, body.GetProperty("nextAttemptNumber").GetInt32());
        Assert.Empty(await ListAsync(app, "?take=200&failedOnly=true"));
        var listed = Assert.Single((await Client.GetFromJsonAsync<JsonElement[]>(Uri(app, "?take=200")))!);
        Assert.Equal("RetryScheduled", listed.GetProperty("state").GetString());
        Assert.Equal("manual_retry", listed.GetProperty("error").GetProperty("code").GetString());
    }

    /// <summary>The console explains each code in its own words.</summary>
    [Theory]
    [InlineData("not-found", HttpStatusCode.NotFound)]
    [InlineData("not-retryable", HttpStatusCode.Conflict)]
    [InlineData("revision-not-active", HttpStatusCode.Conflict)]
    [InlineData("timer-not-active", HttpStatusCode.Conflict)]
    [InlineData("concurrency-forbidden", HttpStatusCode.Conflict)]
    public async Task Refused_retry_names_its_reason_and_changes_nothing(string reason, HttpStatusCode status)
    {
        var app = await CreateAppAsync("cleanup");
        await ActivateAsync(
            app,
            reason == "revision-not-active" ? "revision-2" : "revision-1",
            withTimer: reason != "timer-not-active");
        var run = reason == "not-retryable" ? Succeeded(app, minutesAgo: 5) : Failed(app, minutesAgo: 5);
        if (reason != "not-found")
            await Invocations.InsertOneAsync(run);
        if (reason == "concurrency-forbidden")
            await Invocations.InsertOneAsync(Pending(app, minutesAgo: 1));

        using var response = await RetryAsync(app, run.Id);

        Assert.Equal(status, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal($"function-apps.invocation.{reason}", problem.GetProperty("code").GetString());
        var stored = await Invocations.Find(candidate => candidate.Id == run.Id).SingleOrDefaultAsync();
        Assert.Equal(reason == "not-found" ? null : run.State, stored?.State);
    }

    /// <summary>Records the query that the API sends to the collection of invocations.</summary>
    protected override void ConfigureTestServices(IServiceCollection services) => services.AddSingleton(_ =>
    {
        var name = Invocations.CollectionNamespace;
        var settings = Fixture.Client.Settings.Clone();
        settings.ClusterConfigurator = cluster => cluster.Subscribe<CommandStartedEvent>(command =>
        {
            if (command.CommandName == "find")
                _find = command.Command.DeepClone().AsBsonDocument;
        });
        _recordingClient = new MongoClient(settings);
        return _recordingClient.GetDatabase(name.DatabaseNamespace.DatabaseName)
            .GetCollection<FunctionInvocation>(name.CollectionName);
    });

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        _recordingClient?.Dispose();
    }

    private static string Uri(FunctionApp app, string query) => $"/api/v1/function-apps/{app.Id}/invocations{query}";

    private async Task<string[]> ListAsync(FunctionApp app, string query) =>
        (await Client.GetFromJsonAsync<JsonElement[]>(Uri(app, query)))!
        .Select(item => item.GetProperty("id").GetString()!)
        .ToArray();

    private Task<HttpResponseMessage> RetryAsync(FunctionApp app, string invocationId) =>
        Client.PostAsync(Uri(app, $"/{invocationId}:retry"), content: null);

    /// <summary>Makes a revision live, with the timer that <see cref="Pending" /> uses.</summary>
    private async Task ActivateAsync(
        FunctionApp app,
        string revisionId,
        bool withTimer = true)
    {
        await Fixture.DbContext.FunctionApps.UpdateOneAsync(
            candidate => candidate.Id == app.Id,
            Builders<FunctionApp>.Update.Set(candidate => candidate.ActiveRevisionId, revisionId));
        if (withTimer)
            await Fixture.DbContext.FunctionTimerStates.InsertOneAsync(
                FunctionTimerState.Create(
                    app.TenantId,
                    app.Id,
                    revisionId,
                    $"trigger-{app.Id}",
                    "cleanup",
                    "0 3 * * *",
                    1,
                    TimerConcurrencyPolicy.Forbid,
                    TimerMisfirePolicy.Skip,
                    new FunctionRetryPolicy(3, [5, 30]),
                    _now.AddHours(1),
                    _now));
    }

    private async Task<FunctionApp> CreateAppAsync(string name)
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup(name));
        return await Fixture.Database.InsertPreparedFunctionAppAsync(Data.TenantId, group.Id, name);
    }

    private FunctionInvocation Pending(FunctionApp app, int minutesAgo)
    {
        var createdAtUtc = _now.AddMinutes(-minutesAgo);
        return FunctionInvocation.CreateTimer(
            app.TenantId,
            app.Id,
            "revision-1",
            $"trigger-{app.Id}",
            "cleanup",
            1,
            createdAtUtc,
            new FunctionRetryPolicy(3, [5, 30]),
            createdAtUtc);
    }

    private FunctionInvocation Dispatched(FunctionApp app, int minutesAgo)
    {
        var pending = Pending(app, minutesAgo);
        return pending.AcquireDispatchLease(
            "dispatcher",
            "lease",
            pending.CreatedAtUtc,
            pending.CreatedAtUtc.AddMinutes(5));
    }

    private FunctionInvocation Succeeded(FunctionApp app, int minutesAgo)
    {
        var dispatched = Dispatched(app, minutesAgo);
        return dispatched.MarkRunning("lease", dispatched.CreatedAtUtc)
            .Succeed("lease", dispatched.CreatedAtUtc.AddSeconds(1));
    }

    private FunctionInvocation Failed(FunctionApp app, int minutesAgo)
    {
        var dispatched = Dispatched(app, minutesAgo);
        return dispatched.Fail("lease", Error, dispatched.CreatedAtUtc.AddSeconds(1));
    }

    private FunctionInvocation RetryScheduled(FunctionApp app, int minutesAgo)
    {
        var dispatched = Dispatched(app, minutesAgo);
        return dispatched.ScheduleRetry(
            "lease",
            dispatched.CreatedAtUtc.AddHours(1),
            Error,
            dispatched.CreatedAtUtc.AddSeconds(1));
    }
}
