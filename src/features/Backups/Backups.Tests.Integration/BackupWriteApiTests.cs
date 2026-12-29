// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Backups.Application.Common;
using Pole.Features.Backups.Application.Configuration;
using Pole.Features.Backups.Application.Endpoints.Policies;
using Pole.Features.Backups.Domain;
using Pole.Features.GitOps.Contracts;
using Pole.Testing;
using Pole.Workloads;
using Xunit;

namespace Pole.Features.Backups.Tests.Integration;

/// <summary>Changes of backups by name: which version they need, and what each refusal says.</summary>
[Collection("backup-mongo")]
public sealed class BackupWriteApiTests(
    MongoReplicaSetFixture mongo
) : IAsyncLifetime
{
    private const string Route = "/api/v1/backups";
    private readonly BackupTestSetup _setup = new(mongo);
    private readonly Ownership _git = new();

    public Task InitializeAsync() => mongo.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task A_read_gives_the_version_that_a_change_accepts_once()
    {
        await using var host = await _setup.StartAsync();
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var (destination, policy) = await PrepareAsync(host, client);
        using var storage = await client.GetAsync($"{Route}/destinations/{destination.Id}");
        Assert.Equal(BackupRequests.ETagOf(destination.Id, 1), storage.Headers.ETag!.ToString());
        using var read = await client.GetAsync($"{Route}/policies/{policy.Id}");
        var tag = read.Headers.ETag!.ToString();
        var paused = policy.Update(destination.Name) with { Suspended = true };

        using var changed = await client.SendVersionAsync(HttpMethod.Put, "policies/daily", tag, paused);
        using var repeated = await client.SendVersionAsync(HttpMethod.Put, "policies/daily", tag, paused);
        using var stopped = await client.SendVersionAsync(HttpMethod.Delete, "policies/daily", tag);

        Assert.Equal(
            new SavedBackupResponse(policy.Id, 2),
            await changed.Content.ReadFromJsonAsync<SavedBackupResponse>());
        await AssertProblemAsync(repeated, HttpStatusCode.PreconditionFailed, "backups.version-changed");
        await AssertProblemAsync(stopped, HttpStatusCode.PreconditionFailed, "backups.version-changed");
        var saved = await client.PolicyAsync(policy.Id);
        Assert.Equal((true, 2L, false), (saved.Suspended, saved.Revision, saved.Deleting));
    }

    [Fact]
    public async Task Without_a_version_the_current_one_changes()
    {
        await using var host = await _setup.StartAsync();
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var (destination, policy) = await PrepareAsync(host, client);

        using var changed = await client.SendVersionAsync(
            HttpMethod.Put,
            "policies/daily",
            null,
            policy.Update(destination.Name) with { RetentionDays = 7 });
        using var stopped = await client.SendVersionAsync(HttpMethod.Delete, "policies/daily", null);

        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, stopped.StatusCode);
        var saved = await client.PolicyAsync(policy.Id);
        Assert.Equal((7, true), (saved.RetentionDays, saved.Deleting));
    }

    [Fact]
    public async Task A_name_that_does_not_exist_is_the_same_not_found_for_the_policy_and_for_its_destination()
    {
        await using var host = await _setup.StartAsync();
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var (destination, policy) = await PrepareAsync(host, client);
        var same = policy.Update(destination.Name);

        foreach (var (method, path, body) in new (HttpMethod, string, object?)[]
                 {
                     (HttpMethod.Put, "policies/missing", same),
                     (HttpMethod.Put, "policies/daily", same with { Destination = "missing" }),
                     (HttpMethod.Delete, "policies/missing", null),
                     (HttpMethod.Delete, "destinations/missing", null),
                 })
        {
            using var response = await client.SendVersionAsync(method, path, null, body);
            await AssertProblemAsync(response, HttpStatusCode.NotFound, "backups.not-found");
        }

        Assert.Equal(1, (await client.PolicyAsync(policy.Id)).Revision);
    }

    [Theory]
    [InlineData("""{"destination":"snapshots","schedule":"0 2 * * *","retentionDays":7,"resourceId":"other"}""")]
    [InlineData("""{"destination":"snapshots","schedule":"every night","retentionDays":7}""")]
    [InlineData("""{"destination":"snapshots","schedule":"0 2 * * *","retentionDays":0}""")]
    public async Task A_change_that_the_policy_cannot_keep_is_refused(string body)
    {
        await using var host = await _setup.StartAsync();
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var (_, policy) = await PrepareAsync(host, client);

        using var response = await client.SendVersionAsync(
            HttpMethod.Put,
            "policies/daily",
            null,
            JsonSerializer.Deserialize<JsonElement>(body));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(policy, await client.PolicyAsync(policy.Id));
    }

    [Fact]
    public async Task What_Git_manages_is_changed_only_there()
    {
        await using var host = await _setup.StartAsync(ownership: _git);
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var (destination, policy) = await PrepareAsync(host, client);
        _git.OwnsAll = true;

        using var changed = await client.PutPolicyAsync(
            policy,
            policy.Update(destination.Name) with { RetentionDays = 7 });
        using var stopped = await client.DeletePolicyAsync(policy);
        using var disconnected = await client.DeleteDestinationAsync(destination);

        foreach (var response in new[] { changed, stopped, disconnected })
            await AssertProblemAsync(response, HttpStatusCode.Conflict, "backups.git-owned");
        Assert.Equal(1, (await client.PolicyAsync(policy.Id)).Revision);
    }

    private async Task<(BackupDestinationDto Destination, BackupPolicyDto Policy)> PrepareAsync(
        FeatureTestHost host,
        HttpClient client)
    {
        var storage = await BackupTestSetup.StorageAsync(client);
        using var connected = await client.PostAsJsonAsync(Route + "/destinations", storage);
        connected.EnsureSuccessStatusCode();
        var destination = (await connected.Content.ReadFromJsonAsync<BackupDestinationDto>())!;
        await using var scope = host.Services.CreateAsyncScope();
        var type = ResourceTypeId.Create(host.Services.GetRequiredService<TestBackupProvider>().ResourceType);
        var sourceId = ObjectId.GenerateNewId().ToString();
        await _setup.SeedSourceAsync(
            scope.ServiceProvider,
            storage,
            type,
            sourceId,
            ObjectId.GenerateNewId().ToString());
        using var created = await client.PostAsJsonAsync(
            Route + "/policies",
            new BackupPolicyInput("daily", type.Value, sourceId, destination.Id, "0 2 * * *", false, 30));
        created.EnsureSuccessStatusCode();
        return (destination, (await created.Content.ReadFromJsonAsync<BackupPolicyDto>())!);
    }

    private static async Task AssertProblemAsync(
        HttpResponseMessage response,
        HttpStatusCode status,
        string code)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"{response.StatusCode}: {body}");
        Assert.Equal(code, JsonSerializer.Deserialize<JsonElement>(body).GetProperty("code").GetString());
    }

    private sealed class Ownership : IGitOwnership
    {
        public bool OwnsAll { get; set; }

        public Task<bool> AllowsApplyAsync(
            GitOwnedResourceRequest resource,
            IClientSessionHandle session,
            CancellationToken cancellationToken) => Task.FromResult(!OwnsAll);

        public Task<bool> AllowsRemovalAsync(
            GitOwnedResourceRequest resource,
            IClientSessionHandle session,
            CancellationToken cancellationToken) => Task.FromResult(!OwnsAll);
    }
}
