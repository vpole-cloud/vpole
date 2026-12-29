// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Backups.Application.Commands;
using Pole.Features.Backups.Application.Common;
using Pole.Features.Backups.Application.Configuration;
using Pole.Features.Backups.Application.Endpoints.Destinations;
using Pole.Features.Backups.Application.Endpoints.Policies;
using Pole.Features.Backups.Domain;
using Pole.Features.Core.Multitenancy;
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
    [InlineData(
        """{"destination":"snapshots","schedule":"0 2 * * *","retentionDays":7,"suspended":false,"service":{}}""")]
    [InlineData("""{"destination":"snapshots","schedule":"every night","retentionDays":7,"suspended":false}""")]
    [InlineData("""{"destination":"snapshots","schedule":"0 2 * * *","retentionDays":0,"suspended":false}""")]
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

    /// <summary>With a default, a client that changes only the retention would resume a paused schedule.</summary>
    [Fact]
    public async Task A_change_that_does_not_say_whether_the_schedule_is_suspended_is_refused()
    {
        await using var host = await _setup.StartAsync();
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var (destination, policy) = await PrepareAsync(host, client);
        using var paused = await client.PutPolicyAsync(
            policy,
            policy.Update(destination.Name) with { Suspended = true });
        paused.EnsureSuccessStatusCode();

        using var response = await client.SendVersionAsync(
            HttpMethod.Put,
            "policies/daily",
            null,
            new { destination = destination.Name, policy.Schedule, retentionDays = 7 });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var saved = await client.PolicyAsync(policy.Id);
        Assert.Equal((true, 30, 2L), (saved.Suspended, saved.RetentionDays, saved.Revision));
    }

    [Fact]
    public async Task A_creation_answers_with_the_version_that_a_read_returns()
    {
        await using var host = await _setup.StartAsync();
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var storage = await BackupTestSetup.StorageAsync(client);

        using var created = await client.PostDestinationAsync(storage);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var saved = (await created.Content.ReadFromJsonAsync<SavedBackupResponse>())!;
        using var read = await client.GetAsync(created.Headers.Location);
        Assert.Equal(BackupRequests.ETagOf(saved.Id, saved.Revision), read.Headers.ETag!.ToString());
        Assert.Equal(
            (storage.ResourceGroupId, storage.IsolationScopeId, storage.CredentialSecretId),
            await read.Content.ReadFromJsonAsync<BackupDestinationDto>() is { } destination
                ? (destination.ResourceGroupId, destination.IsolationScopeId, destination.CredentialSecretId)
                : default);
    }

    [Fact]
    public async Task What_a_creation_names_and_cannot_use_is_refused()
    {
        await using var host = await _setup.StartAsync();
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var (destination, existing) = await PrepareAsync(host, client);
        var storage = new CreateBackupDestinationBody(
            "another",
            BackupTestSetup.Group,
            destination.Endpoint,
            destination.Bucket,
            destination.Prefix,
            new(BackupTestSetup.Secret, destination.AccessKeyIdKey, destination.SecretAccessKeyKey));
        var policy = BackupRequests.Policy(existing.ResourceId, destination.Name) with { Name = "weekly" };

        foreach (var (path, body, status, code) in new (string, object, HttpStatusCode, string?)[]
                 {
                     ("destinations", storage with { ResourceGroup = "missing" }, HttpStatusCode.NotFound,
                         "resource-groups.not-found"),
                     ("destinations", storage with { IsolationScope = "missing" }, HttpStatusCode.UnprocessableEntity,
                         "backups.scope-unavailable"),
                     ("destinations", storage with { Credentials = storage.Credentials with { Secret = "missing" } },
                         HttpStatusCode.NotFound, "secrets.not-found"),
                     ("destinations",
                         storage with { Credentials = storage.Credentials with { AccessKeyIdKey = "absent" } },
                         HttpStatusCode.UnprocessableEntity, "backups.credential-keys-missing"),
                     ("destinations", storage with { Name = "Not a name" }, HttpStatusCode.BadRequest, null),
                     ("policies", policy with { Name = "Not a name" }, HttpStatusCode.BadRequest, null),
                     ("policies", policy with { Service = new("Unknown", "any") }, HttpStatusCode.BadRequest, null),
                     ("policies", policy with { Service = new("Secret", BackupTestSetup.Secret) },
                         HttpStatusCode.UnprocessableEntity, "backups.unsupported-provider"),
                     ("policies", policy with { Service = policy.Service with { Name = "missing" } },
                         HttpStatusCode.NotFound, TestBackupSource.NotFound.Code),
                     ("policies", policy with { Destination = "missing" }, HttpStatusCode.NotFound,
                         "backups.not-found"),
                 })
        {
            using var response = await client.PostAsJsonAsync($"{Route}/{path}", body);
            if (code is not null)
                await AssertProblemAsync(response, status, code);
            else
                Assert.Equal(status, response.StatusCode);
        }

        Assert.Single((await client.GetFromJsonAsync<BackupDestinationDto[]>($"{Route}/destinations"))!);
        Assert.Single((await client.GetFromJsonAsync<BackupPolicyDto[]>($"{Route}/policies"))!);
    }

    [Fact]
    public async Task A_destination_with_an_archive_is_not_disconnected()
    {
        await using var host = await _setup.StartAsync();
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var (destination, _) = await PrepareAsync(host, client);

        using var refused = await client.DeleteDestinationAsync(destination);

        await AssertProblemAsync(refused, HttpStatusCode.Conflict, "backups.destination-in-use");
        Assert.Equal(
            destination,
            await client.GetFromJsonAsync<BackupDestinationDto>($"{Route}/destinations/{destination.Id}"));
    }

    /// <summary>
    ///     A user cannot bring the IDs that only a run from Git may use. A field of the old request is refused too: an
    ///     ignored one would look accepted.
    /// </summary>
    [Fact]
    public async Task One_unknown_field_refuses_a_creation_that_is_valid_without_it()
    {
        await using var host = await _setup.StartAsync();
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var storage = await BackupTestSetup.StorageAsync(client);
        var sourceId = await SeedSourceAsync(host, storage);

        await AssertUnknownFieldsRefusedAsync(
            client,
            "destinations",
            storage.Creation(),
            ("accepted",
                new AcceptedBackupDestinationCreation(
                    Id(),
                    storage.ResourceGroupId,
                    storage.IsolationScopeId,
                    storage.CredentialSecretId)),
            ("credentialSecretId", storage.CredentialSecretId));
        var destination = Assert.Single(
            (await client.GetFromJsonAsync<BackupDestinationDto[]>($"{Route}/destinations"))!);
        await AssertUnknownFieldsRefusedAsync(
            client,
            "policies",
            BackupRequests.Policy(sourceId, destination.Name),
            ("accepted",
                new AcceptedBackupPolicyCreation(
                    Id(),
                    new AuthorizedResource(TestBackupSource.Type, sourceId),
                    destination.Id)),
            ("resourceId", sourceId));
    }

    /// <summary>Sends a valid creation with each of the fields and stores nothing, then without them.</summary>
    private static async Task AssertUnknownFieldsRefusedAsync(
        HttpClient client,
        string path,
        object creation,
        params (string Name, object Value)[] fields)
    {
        foreach (var (name, value) in fields)
        {
            var body = JsonSerializer.SerializeToNode(creation, JsonSerializerOptions.Web)!.AsObject();
            body.Add(name, JsonSerializer.SerializeToNode(value, JsonSerializerOptions.Web));
            using var refused = await client.PostAsJsonAsync($"{Route}/{path}", body);
            Assert.Equal((name, HttpStatusCode.BadRequest), (name, refused.StatusCode));
        }

        Assert.Empty((await client.GetFromJsonAsync<JsonElement[]>($"{Route}/{path}"))!);
        using var created = await client.PostAsJsonAsync($"{Route}/{path}", creation);
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
    }

    /// <summary>The body names the keys of a Secret. A key itself, sent by mistake, must not look accepted or remain.</summary>
    [Fact]
    public async Task An_access_key_among_the_credentials_is_refused_and_written_nowhere()
    {
        var leaks = new SecretLeakProbe();
        await using var host = await _setup.StartAsync(leaks: leaks);
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var creation = (await BackupTestSetup.StorageAsync(client)).Creation();
        const string destinations = $"{Route}/destinations";
        var answers = new List<string>();

        await AssertRefusedAsync(HttpMethod.Post, destinations, creation);
        Assert.Empty((await client.GetFromJsonAsync<JsonElement[]>(destinations))!);
        using var created = await client.PostAsJsonAsync(destinations, creation);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var change = new { creation.Endpoint, creation.Bucket, creation.Prefix, creation.Credentials };
        await AssertRefusedAsync(HttpMethod.Put, $"{destinations}/{creation.Name}", change);
        Assert.Equal(1, Assert.Single((await client.GetFromJsonAsync<BackupDestinationDto[]>(destinations))!).Revision);
        using var changed = await client.PutAsJsonAsync($"{destinations}/{creation.Name}", change);
        Assert.True(changed.IsSuccessStatusCode, await changed.Content.ReadAsStringAsync());

        Assert.Contains(leaks.Lines, line => line.Contains("JSON", StringComparison.Ordinal));
        await leaks.AssertNoneAsync(mongo.Database, answers, "String", "log", "BackupDestinations");

        async Task AssertRefusedAsync(
            HttpMethod method,
            string route,
            object valid)
        {
            var body = JsonSerializer.SerializeToNode(valid, JsonSerializerOptions.Web)!.AsObject();
            body["credentials"]!.AsObject().Add("secretAccessKey", SecretLeakProbe.Marker);
            using var request = new HttpRequestMessage(method, route);
            request.Content = JsonContent.Create(body);
            using var refused = await client.SendAsync(request);
            Assert.Equal((method, HttpStatusCode.BadRequest), (method, refused.StatusCode));
            answers.Add($"{refused.Headers} {await refused.Content.ReadAsStringAsync()}");
        }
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
        var destination = await client.ConnectAsync(storage);
        var sourceId = await SeedSourceAsync(host, storage);
        return (destination, await client.BackUpAsync(sourceId, destination));
    }

    private async Task<string> SeedSourceAsync(FeatureTestHost host, BackupDestinationInput storage)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var type = ResourceTypeId.Create(host.Services.GetRequiredService<TestBackupProvider>().ResourceType);
        var sourceId = Id();
        await _setup.SeedSourceAsync(scope.ServiceProvider, storage, type, sourceId, Id());
        return sourceId;
    }

    private static string Id() => ObjectId.GenerateNewId().ToString();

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
