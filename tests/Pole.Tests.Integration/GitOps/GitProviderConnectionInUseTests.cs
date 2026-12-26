// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.GitOps.Application.Endpoints.Sources;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitProviders.Application.Common;
using Pole.Features.GitProviders.Domain;
using Pole.Tests.Integration.Http;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>Disconnect of a GitHub connection that GitOps sources read through.</summary>
[Collection(IntegrationTestCollection.Global3)]
public sealed partial class GitProviderConnectionInUseTests(
    MongoReplicaSetFixture fixture
) : IsolatedRepositorySourceApiTestBase(fixture)
{
    [Theory]
    [InlineData(GitSourceActivity.Active)]
    [InlineData(GitSourceActivity.Paused)]
    [InlineData(GitSourceActivity.Detaching)]
    public async Task Disconnect_is_refused_and_names_the_source_while_it_can_read_the_repository(
        GitSourceActivity activity)
    {
        var connection = await ConnectAsync();
        var source = await CreateSourceAsync(connection.Id);
        await BringToAsync(source, activity);

        using var response = await DisconnectAsync(connection.Id);

        var problem = await AssertProblem(response, HttpStatusCode.Conflict, InUse);
        Assert.Equal(1, problem.GetProperty("sourceCount").GetInt32());
        var named = Assert.Single(problem.GetProperty("sources").EnumerateArray());
        Assert.Equal(source.Id, named.GetProperty("id").GetString());
        Assert.Equal(GitHubClient.Repository.HtmlUrl, named.GetProperty("displayUrl").GetString());
        Assert.Equal("9001", named.GetProperty("externalRepositoryId").GetString());
        Assert.Equal("main", named.GetProperty("branch").GetString());
        Assert.Equal("manifests", named.GetProperty("manifestDirectory").GetString());
        Assert.True(await ExistsAsync(connection.Id));
    }

    [Fact]
    public async Task Disconnect_names_at_most_five_sources_and_counts_all()
    {
        var connection = await ConnectAsync();
        foreach (var index in Enumerable.Range(0, 7))
            await CreateSourceAsync(connection.Id, $"branch-{index}");

        using var response = await DisconnectAsync(connection.Id);

        var problem = await AssertProblem(response, HttpStatusCode.Conflict, InUse);
        Assert.Equal(7, problem.GetProperty("sourceCount").GetInt32());
        Assert.Equal(
            Enumerable.Range(0, 5).Select(index => $"branch-{index}"),
            problem.GetProperty("sources").EnumerateArray().Select(item => item.GetProperty("branch").GetString()));
    }

    [Fact]
    public async Task Disconnect_tells_a_caller_who_cannot_read_sources_only_that_they_exist()
    {
        var connection = await ConnectAsync();
        var source = await CreateSourceAsync(connection.Id);
        mayReadSources = false;

        using var response = await DisconnectAsync(connection.Id);

        var problem = await AssertProblem(response, HttpStatusCode.Conflict, InUse);
        Assert.Equal(
            ["code", "connectionId", "status", "title", "type"],
            problem.EnumerateObject()
                .Select(item => item.Name)
                .Where(name => name != "traceId")
                .Order(StringComparer.Ordinal));
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(source.Id, body, StringComparison.Ordinal);
        Assert.DoesNotContain(GitHubClient.Repository.HtmlUrl, body, StringComparison.Ordinal);
        Assert.DoesNotContain(problem.GetProperty("title").GetString()!, character => char.IsAsciiDigit(character));
        Assert.True(await ExistsAsync(connection.Id));
    }

    [Fact]
    public async Task A_source_of_another_tenant_neither_blocks_nor_appears()
    {
        var connection = await ConnectAsync();
        await Documents.InsertOneAsync(
            RepositorySourceFactory.Create(
                new GitSourceIdentity(ObjectId.GenerateNewId().ToString(), ObjectId.GenerateNewId().ToString()),
                new GitRepositoryLocation("GitHub", connection.Id, "9001", "main", "manifests"),
                new GitSyncPolicy(TimeSpan.FromMinutes(5)),
                new GitSourceAudit(Data.UserId, DateTime.UtcNow),
                "key",
                "hash",
                "https://github.com/other/repository"));

        using var response = await DisconnectAsync(connection.Id);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.False(await ExistsAsync(connection.Id));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task A_source_can_be_detached_and_its_connection_removed_when_GitHub_refuses_the_connection(
        HttpStatusCode answer)
    {
        var connection = await ConnectAsync();
        var source = await CreateSourceAsync(connection.Id);
        await Run(source.Id);
        Assert.Equal(1, (await Read(source.Id))!.Inventory.Owned);
        Refuse(answer);

        await PlanAsync(source.Id, new { intent = "Detach", expectedRevision = source.Revision });
        await Run(source.Id);

        Assert.Equal(GitSourceActivity.Detached, (await Read(source.Id))!.Activity);
        using var response = await DisconnectAsync(connection.Id);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.False(await ExistsAsync(connection.Id));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task A_source_can_move_away_from_a_connection_that_GitHub_refuses(HttpStatusCode answer)
    {
        var connection = await ConnectAsync();
        var source = await CreateSourceAsync(connection.Id);
        await Run(source.Id);
        var next = await ConnectAsync("next-git", "43");
        Refuse(answer);

        await PlanAsync(source.Id, Move(source, next.Id));

        // The move is confirmed, so nothing reads through the old connection any more, even before the run.
        using var response = await DisconnectAsync(connection.Id);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        await Run(source.Id);
        var moved = (await Read(source.Id))!;
        Assert.Equal(next.Id, moved.Repository.ConnectionId);
        Assert.Equal(RepositoryRunStatus.ConfigurationApplied, moved.LatestRun!.Status);
        using var refused = await DisconnectAsync(next.Id);
        await AssertProblem(refused, HttpStatusCode.Conflict, InUse);
    }

    [Fact]
    public async Task A_run_that_still_reads_keeps_its_connection_until_the_move_is_confirmed()
    {
        var connection = await ConnectAsync();
        var next = await ConnectAsync("next-git", "43");
        var source = await CreateSourceAsync(connection.Id);
        GitHubClient.BeforeRepositoryRead = async _ =>
        {
            GitHubClient.BeforeRepositoryRead = null;
            var plan = await CreatePlanAsync(source.Id, Move(source, next.Id));
            using var refused = await DisconnectAsync(connection.Id);
            await AssertProblem(refused, HttpStatusCode.Conflict, InUse);
            using var confirmed = await ConfirmAsync(source.Id, plan);
            Assert.Equal(HttpStatusCode.Accepted, confirmed.StatusCode);
            using var response = await DisconnectAsync(connection.Id);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        };

        // The first run lost its source to the move, so it ends without a result; the second one is the move.
        await Run(source.Id);
        Assert.Equal(RepositoryRunStatus.Queued, (await Read(source.Id))!.Status);
        await Run(source.Id);

        var moved = (await Read(source.Id))!;
        Assert.Equal(RepositoryRunStatus.ConfigurationApplied, moved.LatestRun!.Status);
        Assert.Equal(next.Id, moved.Repository.ConnectionId);
    }

    [Fact]
    public async Task An_open_move_plan_does_not_keep_its_connection_and_cannot_be_confirmed_without_it()
    {
        var connection = await ConnectAsync();
        var source = await CreateSourceAsync(connection.Id);
        await Run(source.Id);
        var next = await ConnectAsync("next-git", "43");
        var plan = await CreatePlanAsync(source.Id, Move(source, next.Id));

        using var response = await DisconnectAsync(next.Id);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        using var confirmed = await ConfirmAsync(source.Id, plan);
        await AssertProblem(confirmed, HttpStatusCode.Conflict, "gitops.preview-input-unavailable");
        Assert.Equal(connection.Id, (await Read(source.Id))!.Repository.ConnectionId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disconnect_repeats_its_check_when_a_source_starts_to_use_the_connection_meanwhile(bool move)
    {
        var connection = await ConnectAsync();
        var other = await ConnectAsync("next-git", "43");
        var source = move ? await CreateSourceAsync(other.Id) : null;
        if (source is not null)
            await Run(source.Id);
        afterUseCheck = async () =>
        {
            if (source is null)
                await CreateSourceAsync(connection.Id);
            else
                await PlanAsync(source.Id, Move(source, connection.Id));
        };

        using var response = await DisconnectAsync(connection.Id);

        await AssertProblem(response, HttpStatusCode.Conflict, InUse);
        Assert.Equal(2, usesChecked);
        Assert.True(await ExistsAsync(connection.Id));
    }

    [Fact]
    public async Task A_source_is_not_created_when_its_connection_disappears_after_the_access_check()
    {
        var connection = await ConnectAsync();
        GitHubClient.BeforeRepositoryRead = async _ =>
        {
            GitHubClient.BeforeRepositoryRead = null;
            using var response = await DisconnectAsync(connection.Id);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        };

        using var created = await PostSourceAsync(connection.Id);

        await AssertProblem(created, HttpStatusCode.Forbidden, "gitops.repository-access-denied");
        Assert.Equal(0, await Documents.CountDocumentsAsync(_ => true));
    }

    [Fact]
    public async Task A_move_is_not_confirmed_when_its_connection_disappears_after_the_access_check()
    {
        var connection = await ConnectAsync();
        var source = await CreateSourceAsync(connection.Id);
        await Run(source.Id);
        var next = await ConnectAsync("next-git", "43");
        var plan = await CreatePlanAsync(source.Id, Move(source, next.Id));
        // The confirmation reads the repository for the access and again for the head of the branch.
        var reads = 0;
        GitHubClient.BeforeRepositoryRead = async _ =>
        {
            if (++reads != 2)
                return;
            using var response = await DisconnectAsync(next.Id);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        };

        using var confirmed = await ConfirmAsync(source.Id, plan);

        Assert.Equal(2, reads);
        await AssertProblem(confirmed, HttpStatusCode.Conflict, "gitops.preview-input-unavailable");
        var current = (await Read(source.Id))!;
        Assert.Equal(connection.Id, current.Repository.ConnectionId);
        Assert.Equal(source.Revision, current.Revision);
    }

    [Fact]
    public async Task A_confirmed_move_runs_to_its_end_when_the_repository_declares_a_repository_of_the_new_connection()
    {
        var connection = await ConnectAsync();
        var next = await ConnectAsync("next-git", "43");
        Publish(Group("kept"), Group("dropped"), DeclaredRepository("next-git"));
        var source = await CreateSourceAsync(connection.Id, publish: false);
        await Run(source.Id);
        Assert.Equal(3, (await Read(source.Id))!.Inventory.Owned);
        // The missing group gives the plan an action, so its run compares every pinned version again.
        Publish(Group("kept"), DeclaredRepository("next-git"));

        await PlanAsync(source.Id, Move(source, next.Id));
        await Run(source.Id);

        var moved = (await Read(source.Id))!;
        Assert.Empty(moved.LatestRun!.Diagnostics);
        Assert.Equal(RepositoryRunStatus.ConfigurationApplied, moved.LatestRun.Status);
        Assert.Equal(next.Id, moved.Repository.ConnectionId);
    }

    [Fact]
    public async Task A_connection_stored_before_the_fence_still_reads_and_takes_sources()
    {
        var connection = await ConnectAsync();
        await Fixture.Database
            .GetCollection<BsonDocument>("GitProviderConnections")
            .UpdateManyAsync(
                Builders<BsonDocument>.Filter.Empty,
                Builders<BsonDocument>.Update.Unset("GitSourceFence"));

        using var list = await Client.GetAsync("/api/v1/git-provider-connections/");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        await CreateSourceAsync(connection.Id);

        using var response = await DisconnectAsync(connection.Id);
        await AssertProblem(response, HttpStatusCode.Conflict, InUse);
    }
}
