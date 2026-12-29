// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Backups.Application;
using Pole.Features.Backups.Application.Common;
using Pole.Features.Backups.Application.Configuration;
using Pole.Features.Backups.Application.Endpoints.Destinations;
using Pole.Features.Backups.Application.Destinations;
using Pole.Features.Backups.Domain;
using Pole.Features.Outbox.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Secrets.Contracts;
using Pole.Testing;
using Xunit;

namespace Pole.Features.Backups.Tests.Integration;

[Collection("backup-mongo")]
public sealed class BackupDestinationWriteTests(
    MongoReplicaSetFixture mongo
) : IAsyncLifetime
{
    private const string Route = "/api/v1/backups/destinations";
    private readonly BackupTestSetup setup = new(mongo);

    public Task InitializeAsync() => mongo.ResetDatabaseAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Duplicate_name_reports_its_actual_index_and_aborts_registration_grant_and_outbox()
    {
        await using var host = await setup.StartAsync();
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var input = await BackupTestSetup.StorageAsync(client);
        using var created = await client.PostAsJsonAsync(Route, input);
        created.EnsureSuccessStatusCode();
        var outbox = mongo.Database.GetCollection<OutboxMessage>("OutboxMessages");
        var baseline = await outbox.CountDocumentsAsync(_ => true);
        await using var scope = host.Services.CreateAsyncScope();
        var writes = scope.ServiceProvider.GetRequiredService<BackupDestinationWrites>();
        var duplicateId = ObjectId.GenerateNewId().ToString();
        Assert.IsType<BackupDestinationNameAlreadyExists>(
            (await writes.CreateAsync(
                new(TestPlatformDefaults.TenantId, duplicateId, input, BackupTestSetup.Actor),
                default)).Value);
        var registration = await scope.ServiceProvider.GetRequiredService<LoadRegisteredResource>()(
            new(TestPlatformDefaults.TenantId, BackupResourceTypes.Destination, duplicateId),
            default);
        Assert.Null(registration);
        var grant = await scope.ServiceProvider.GetRequiredService<ReadConsumerSecretValues>()(
            new(
                TestPlatformDefaults.TenantId,
                input.ResourceGroupId,
                input.IsolationScopeId,
                BackupResourceTypes.Destination,
                duplicateId,
                input.CredentialSecretId,
                [input.AccessKeyIdKey]),
            default);
        Assert.IsType<ConsumerSecretAccessDenied>(grant.Value);
        using var duplicate = await client.PostAsJsonAsync(Route, input);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal(
            "backups.destination-name-exists",
            (await duplicate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal(
            1,
            await mongo.Database.GetCollection<BackupDestination>("BackupDestinations").CountDocumentsAsync(_ => true));
        Assert.Equal(baseline, await outbox.CountDocumentsAsync(_ => true));
    }

    [Fact]
    public async Task The_same_values_change_nothing_and_another_value_is_refused_with_its_field()
    {
        await using var host = await setup.StartAsync();
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var input = await BackupTestSetup.StorageAsync(client);
        using var created = await client.PostAsJsonAsync(Route, input);
        created.EnsureSuccessStatusCode();
        var destination = (await created.Content.ReadFromJsonAsync<BackupDestinationDto>())!;
        var documents = mongo.Database.GetCollection<BackupDestination>("BackupDestinations");
        var before = await documents.Find(d => d.Id == destination.Id).SingleAsync();
        var outbox = mongo.Database.GetCollection<OutboxMessage>("OutboxMessages");
        var baseline = await outbox.CountDocumentsAsync(_ => true);
        var same = new UpdateBackupDestinationBody(
            input.Endpoint,
            input.Bucket,
            input.Prefix,
            new("storage", input.AccessKeyIdKey, input.SecretAccessKeyKey));

        Task<HttpResponseMessage> Put(UpdateBackupDestinationBody body, long revision = 1) => client.SendVersionAsync(
            HttpMethod.Put,
            $"destinations/{destination.Name}",
            BackupRequests.ETagOf(destination.Id, revision),
            body);

        using var unchanged = await Put(same);
        Assert.Equal(HttpStatusCode.OK, unchanged.StatusCode);
        Assert.Equal(
            new SavedBackupResponse(destination.Id, destination.Revision),
            await unchanged.Content.ReadFromJsonAsync<SavedBackupResponse>());
        using var stale = await Put(same, 2);
        await AssertProblemAsync(stale, HttpStatusCode.PreconditionFailed, "backups.version-changed");
        foreach (var (body, field) in new[]
                 {
                     (same with { Endpoint = "https://other.example" }, "endpoint"),
                     (same with { Bucket = "other-bucket" }, "bucket"),
                     (same with { Prefix = "other" }, "prefix"),
                     (same with { Credentials = same.Credentials with { AccessKeyIdKey = "other" } },
                         "credentials.accessKeyIdKey"),
                 })
        {
            using var refused = await Put(body);
            var problem = await AssertProblemAsync(
                refused,
                HttpStatusCode.UnprocessableEntity,
                "backups.destination-field-fixed");
            Assert.Equal(field, problem.GetProperty("field").GetString());
        }

        // A field that a destination keeps, but the request cannot name, must not look accepted.
        using var unknown = await client.SendVersionAsync(
            HttpMethod.Put,
            $"destinations/{destination.Name}",
            null,
            new { same.Endpoint, same.Bucket, same.Prefix, same.Credentials, resourceGroup = "other" });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal(before, await documents.Find(d => d.Id == destination.Id).SingleAsync());
        Assert.Equal(baseline, await outbox.CountDocumentsAsync(_ => true));
    }

    private static async Task<JsonElement> AssertProblemAsync(
        HttpResponseMessage response,
        HttpStatusCode status,
        string code)
    {
        Assert.Equal(status, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(code, problem.GetProperty("code").GetString());
        return problem;
    }

    [Fact]
    public async Task Unavailable_credentials_reject_creation_and_abort_the_resource_registration()
    {
        await using var host = await setup.StartAsync();
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var input = await BackupTestSetup.StorageAsync(client);
        input = input with { CredentialSecretId = ObjectId.GenerateNewId().ToString() };
        await using var scope = host.Services.CreateAsyncScope();
        var writes = scope.ServiceProvider.GetRequiredService<BackupDestinationWrites>();
        var id = ObjectId.GenerateNewId().ToString();
        Assert.IsType<BackupDestinationCredentialGrantDenied>(
            (await writes.CreateAsync(new(TestPlatformDefaults.TenantId, id, input, BackupTestSetup.Actor), default))
            .Value);
        Assert.Null(
            await scope.ServiceProvider.GetRequiredService<LoadRegisteredResource>()(
                new(TestPlatformDefaults.TenantId, BackupResourceTypes.Destination, id),
                default));
        Assert.Equal(
            0,
            await mongo.Database.GetCollection<BackupDestination>("BackupDestinations").CountDocumentsAsync(_ => true));
    }

    [Fact]
    public async Task An_unrelated_unique_index_failure_keeps_the_standard_exception_path()
    {
        await using var host = await setup.StartAsync();
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var input = await BackupTestSetup.StorageAsync(client);
        using var created = await client.PostAsJsonAsync(Route, input);
        created.EnsureSuccessStatusCode();
        var documents = mongo.Database.GetCollection<BackupDestination>("BackupDestinations");
        await documents.Indexes.CreateOneAsync(
            new CreateIndexModel<BackupDestination>(
                Builders<BackupDestination>.IndexKeys.Ascending(d => d.TenantId).Ascending(d => d.ResourceGroupId),
                new CreateIndexOptions { Name = "UX_tests_Destination_Group", Unique = true }));
        await using var scope = host.Services.CreateAsyncScope();
        var writes = scope.ServiceProvider.GetRequiredService<BackupDestinationWrites>();
        var error = await Assert.ThrowsAsync<MongoWriteException>(() => writes.CreateAsync(
            new(
                TestPlatformDefaults.TenantId,
                ObjectId.GenerateNewId().ToString(),
                input with { Name = "secondary" },
                BackupTestSetup.Actor),
            default));
        Assert.Equal(ServerErrorCategory.DuplicateKey, error.WriteError.Category);
        Assert.Equal(1, await documents.CountDocumentsAsync(_ => true));
    }
}
