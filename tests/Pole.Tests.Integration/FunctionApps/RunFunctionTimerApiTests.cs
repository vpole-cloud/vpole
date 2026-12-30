// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Functions.Domain;
using Pole.Functions.Protocol;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.FunctionApps;

/// <summary>What a client of the API sends and gets when it runs a timer.</summary>
[Collection(IntegrationTestCollection.Global2)]
public sealed class RunFunctionTimerApiTests(
    MongoReplicaSetFixture fixture
) : IsolatedApiIntegrationTestBase(fixture)
{
    private const string Name = "reports";

    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    private IMongoCollection<FunctionInvocation> Invocations => Fixture.DbContext.FunctionInvocations;

    [Fact]
    public async Task Accepted_run_is_listed_with_the_person_who_started_it()
    {
        var app = await CreateAppAsync();

        using var response = await RunAsync();
        using var repeated = await RunAsync();

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, repeated.StatusCode);
        var id = await PropertyAsync(response, "invocationId");
        Assert.Equal(id, await PropertyAsync(repeated, "invocationId"));
        await Invocations.InsertOneAsync(Planned(app));
        var runs = (await Client.GetFromJsonAsync<JsonElement[]>(
            $"/api/v1/function-apps/{app.Id}/invocations?take=10"))!;
        Assert.Equal(2, runs.Length);
        var starter = Assert.Single(runs, run => run.GetProperty("id").GetString() == id).GetProperty("startedBy");
        Assert.Equal(Data.User.UserId, starter.GetProperty("userId").GetString());
        Assert.Equal(Data.User.Email, starter.GetProperty("email").GetString());
        Assert.Equal(
            JsonValueKind.Null,
            Assert.Single(runs, run => run.GetProperty("id").GetString() != id).GetProperty("startedBy").ValueKind);
    }

    /// <summary>The console explains each code in its own words.</summary>
    [Theory]
    [InlineData("function-apps.not-found", HttpStatusCode.NotFound)]
    [InlineData("function-apps.handler.not-found", HttpStatusCode.NotFound)]
    [InlineData("function-apps.run.no-active-revision", HttpStatusCode.Conflict)]
    [InlineData("function-apps.run.not-a-timer", HttpStatusCode.Conflict)]
    [InlineData("function-apps.run.timer-not-active", HttpStatusCode.Conflict)]
    [InlineData("function-apps.run.concurrency-forbidden", HttpStatusCode.Conflict)]
    [InlineData("function-apps.run.already-requested", HttpStatusCode.Conflict)]
    public async Task Refused_run_names_its_reason_and_stores_nothing(string code, HttpStatusCode status)
    {
        var app = await CreateAppAsync(
            active: code != "function-apps.run.no-active-revision",
            enabled: code != "function-apps.run.timer-not-active");
        if (code == "function-apps.run.concurrency-forbidden")
            await Invocations.InsertOneAsync(Planned(app));
        if (code == "function-apps.run.already-requested")
            (await RunAsync(key: "earlier")).EnsureSuccessStatusCode().Dispose();
        var before = await Invocations.CountDocumentsAsync(FilterDefinition<FunctionInvocation>.Empty);

        using var response = await RunAsync(
            name: code == "function-apps.not-found" ? "unknown" : Name,
            handler: code switch
            {
                "function-apps.handler.not-found" => "unknown",
                "function-apps.run.not-a-timer" => "status",
                _ => "cleanup",
            });

        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, await PropertyAsync(response, "code"));
        Assert.Equal(before, await Invocations.CountDocumentsAsync(FilterDefinition<FunctionInvocation>.Empty));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(null)]
    [InlineData(129)]
    public async Task Key_is_required_and_has_a_limit(object? key)
    {
        await CreateAppAsync();

        using var response = await RunAsync(key: key is int length ? new string('k', length) : (string?)key);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(await Invocations.Find(FilterDefinition<FunctionInvocation>.Empty).ToListAsync());
    }

    [Fact]
    public async Task Condition_refuses_another_function_with_the_name_and_accepts_every_revision_of_this_one()
    {
        var app = await CreateAppAsync();

        using var another = await RunAsync(ifMatch: $"\"{ObjectId.GenerateNewId()}.1\"");
        using var unreadable = await RunAsync(ifMatch: "\"something\"");

        Assert.Equal(HttpStatusCode.PreconditionFailed, another.StatusCode);
        Assert.Equal("function-apps.version-changed", await PropertyAsync(another, "code"));
        Assert.Equal(HttpStatusCode.PreconditionFailed, unreadable.StatusCode);
        Assert.Empty(await Invocations.Find(FilterDefinition<FunctionInvocation>.Empty).ToListAsync());

        using var older = await RunAsync(ifMatch: $"\"{app.Id}.0\"");
        Assert.Equal(HttpStatusCode.Accepted, older.StatusCode);
    }

    private async Task<HttpResponseMessage> RunAsync(
        string name = Name,
        string handler = "cleanup",
        string? key = "key-1",
        string? ifMatch = null)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/function-apps/{name}/handlers/{handler}:run");
        request.Content = JsonContent.Create(new { idempotencyKey = key });
        if (ifMatch is not null)
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return await Client.SendAsync(request);
    }

    private static async Task<string?> PropertyAsync(HttpResponseMessage response, string name) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty(name).GetString();

    private async Task<FunctionApp> CreateAppAsync(bool active = true, bool enabled = true)
    {
        var group = await Fixture.DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup(Name));
        var created = FunctionAppFactory.Create(
            Data.TenantId,
            group.Id,
            new FunctionPlacementIdentity(
                ObjectId.GenerateNewId().ToString(),
                ObjectId.GenerateNewId().ToString(),
                TestData.DefaultDeploymentTargetId),
            Name,
            Name,
            Spec(),
            [],
            _now);
        var app = created.FunctionApp with
        {
            ActiveRevisionId = active ? created.Revision.Id : null,
            PendingRevisionId = active ? null : created.Revision.Id,
        };
        await Fixture.DbContext.FunctionApps.InsertOneAsync(app);
        await Fixture.DbContext.FunctionRevisions.InsertOneAsync(created.Revision);
        await Fixture.DbContext.FunctionTimerStates.InsertOneAsync(
            FunctionTimerState.Create(
                    app.TenantId,
                    app.Id,
                    created.Revision.Id,
                    TriggerId(created.Revision),
                    "cleanup",
                    "0 3 * * *",
                    1,
                    TimerConcurrencyPolicy.Forbid,
                    TimerMisfirePolicy.Skip,
                    new FunctionRetryPolicy(3, [5, 30]),
                    _now.AddHours(1),
                    _now) with
                {
                    Enabled = enabled,
                });
        _triggerId = TriggerId(created.Revision);
        _revisionId = created.Revision.Id;
        return app;
    }

    private string? _revisionId;
    private string? _triggerId;

    private FunctionInvocation Planned(FunctionApp app) => FunctionInvocation.CreateTimer(
        app.TenantId,
        app.Id,
        _revisionId!,
        _triggerId!,
        "cleanup",
        1,
        _now.AddMinutes(-1),
        new FunctionRetryPolicy(3, [5, 30]),
        _now.AddMinutes(-1));

    private static string TriggerId(FunctionRevision revision) =>
        revision.Spec.Handlers.Single(handler => handler.Name == "cleanup").Trigger.TriggerId;

    private static FunctionRevisionSpecInput Spec() => new(
        new FunctionImage("registry.example", "team/functions", "v1", Digest: null, PullSecretName: null),
        PoleFunctionProtocol.Version,
        new FunctionConfiguration(
            ImmutableDictionary<string, string>.Empty,
            ImmutableDictionary<string, FunctionSecretReference>.Empty),
        new FunctionResources(new FunctionResourceValues(100, 128), new FunctionResourceValues(500, 512)),
        new FunctionScalingPolicy(0, 5, 4, 8, 30, 30),
        [
            new FunctionHandlerSpec(
                "cleanup",
                1,
                new TimerFunctionTriggerSpec(
                    "",
                    "0 3 * * *",
                    "UTC",
                    TimerConcurrencyPolicy.Forbid,
                    TimerMisfirePolicy.Skip,
                    ScheduleVersion: 1,
                    Retry: new FunctionRetryPolicy(3, [5, 30]))),
            new FunctionHandlerSpec(
                "status",
                1,
                new HttpFunctionTriggerSpec("", "status", ["GET"], FunctionExposure.Internal)),
        ],
        InternetAccess: false);
}
