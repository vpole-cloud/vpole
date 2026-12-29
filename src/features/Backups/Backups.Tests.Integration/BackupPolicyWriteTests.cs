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
using Pole.Features.Backups.Application.Policies;
using Pole.Features.Backups.Domain;
using Pole.Features.Outbox.Domain;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Testing;
using Pole.Workloads;
using Xunit;

namespace Pole.Features.Backups.Tests.Integration;

[Collection("backup-mongo")]
public sealed class BackupPolicyWriteTests(
    MongoReplicaSetFixture mongo
) : IAsyncLifetime
{
    private const string Route = "/api/v1/backups";
    private readonly BackupTestSetup setup = new(mongo);

    public Task InitializeAsync() => mongo.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Creation_reports_the_actual_unique_constraint_and_aborts_staged_archive(bool sameSource)
    {
        await using var host = await setup.StartAsync();
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var storage = await BackupTestSetup.StorageAsync(client);
        var destination = await client.ConnectAsync(storage);
        await using var scope = host.Services.CreateAsyncScope();
        var type = ResourceTypeId.Create(host.Services.GetRequiredService<TestBackupProvider>().ResourceType);
        var sourceId = Id();
        await setup.SeedSourceAsync(scope.ServiceProvider, storage, type, sourceId, Id());
        var input = BackupRequests.Policy(sourceId, destination.Name);
        await client.BackUpAsync(sourceId, destination);
        var otherSource = sameSource ? sourceId : Id();
        if (!sameSource)
            await setup.SeedSourceAsync(scope.ServiceProvider, storage, type, otherSource, Id());
        var outbox = mongo.Database.GetCollection<OutboxMessage>("OutboxMessages");
        var baseline = await outbox.CountDocumentsAsync(_ => true);

        using var duplicate = await client.PostPolicyAsync(
            sameSource ? input with { Name = "weekly" } : BackupRequests.Policy(otherSource, destination.Name));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        using var problem = JsonDocument.Parse(await duplicate.Content.ReadAsStringAsync());
        Assert.Equal(
            sameSource ? "backups.source-policy-exists" : "backups.policy-name-exists",
            problem.RootElement.GetProperty("code").GetString());
        Assert.Equal(
            1,
            await mongo.Database.GetCollection<BackupPolicy>("BackupPolicies").CountDocumentsAsync(_ => true));
        Assert.Equal(
            1,
            await mongo.Database.GetCollection<BackupArchive>("BackupArchives").CountDocumentsAsync(_ => true));
        Assert.Equal(baseline, await outbox.CountDocumentsAsync(_ => true));
    }

    [Fact]
    public async Task Concurrent_updates_have_one_winner_and_noop_does_not_write_fences_or_events()
    {
        await using var host = await setup.StartAsync();
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var storage = await BackupTestSetup.StorageAsync(client);
        var destination = await client.ConnectAsync(storage);
        await using var scope = host.Services.CreateAsyncScope();
        var type = ResourceTypeId.Create(host.Services.GetRequiredService<TestBackupProvider>().ResourceType);
        var sourceId = Id();
        await setup.SeedSourceAsync(scope.ServiceProvider, storage, type, sourceId, Id());
        var policy = await client.BackUpAsync(sourceId, destination);
        var outbox = mongo.Database.GetCollection<OutboxMessage>("OutboxMessages");
        var baseline = await outbox.CountDocumentsAsync(_ => true);

        Task<HttpResponseMessage> Update(string schedule) => client.PutPolicyAsync(
            policy,
            policy.Update(destination.Name) with { Schedule = schedule });

        var responses = await Task.WhenAll(Update("0 3 * * *"), Update("0 4 * * *"));
        using var winner = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK);
        using var loser = Assert.Single(
            responses,
            response => response.StatusCode == HttpStatusCode.PreconditionFailed);
        var saved = await client.PolicyAsync(policy.Id);
        Assert.Equal(2, saved.Revision);
        Assert.Equal(baseline + 2, await outbox.CountDocumentsAsync(_ => true));
        var destinations = mongo.Database.GetCollection<BackupDestination>("BackupDestinations");
        var beforeNoop = await destinations.Find(value => value.Id == destination.Id).SingleAsync();

        using var noop = await client.PutPolicyAsync(saved, saved.Update(destination.Name));
        noop.EnsureSuccessStatusCode();
        Assert.Equal(
            new SavedBackupResponse(saved.Id, saved.Revision),
            await noop.Content.ReadFromJsonAsync<SavedBackupResponse>());
        Assert.Equal(beforeNoop, await destinations.Find(value => value.Id == destination.Id).SingleAsync());
        Assert.Equal(baseline + 2, await outbox.CountDocumentsAsync(_ => true));
    }

    [Fact]
    public async Task Replacement_keeps_the_retired_storage_identity_and_creates_a_separate_archive()
    {
        await using var host = await setup.StartAsync();
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var storage = await BackupTestSetup.StorageAsync(client);
        var first = await client.ConnectAsync(storage);
        var second = await client.ConnectAsync(
            storage with { Name = "secondary", Bucket = "second-backups", Prefix = "second" });
        await using var scope = host.Services.CreateAsyncScope();
        var type = ResourceTypeId.Create(host.Services.GetRequiredService<TestBackupProvider>().ResourceType);
        var sourceId = Id();
        await setup.SeedSourceAsync(scope.ServiceProvider, storage, type, sourceId, Id());
        var policy = await client.BackUpAsync(sourceId, first);
        var archives = mongo.Database.GetCollection<BackupArchive>("BackupArchives");
        var original = await archives.Find(value => value.Id == policy.ArchiveId).SingleAsync();

        using var replaced = await client.PutPolicyAsync(policy, policy.Update(second.Name));
        replaced.EnsureSuccessStatusCode();
        var saved = await client.PolicyAsync(policy.Id);
        Assert.NotEqual(original.Id, saved.ArchiveId);
        var retained = await archives.Find(value => value.Id == original.Id).SingleAsync();
        Assert.False(retained.Active);
        Assert.Equal(original.Storage, retained.Storage);
        Assert.Equal(original.Placement, retained.Placement);
        Assert.Equal(original.ServerName, retained.ServerName);
        var active = await archives.Find(value => value.Id == saved.ArchiveId).SingleAsync();
        Assert.True(active.Active);
        Assert.Equal(second.Id, active.DestinationId);
        Assert.Equal("second-backups", active.Storage.Bucket);
        Assert.Equal("second", active.Storage.Prefix);
        Assert.NotEqual(retained.Placement.CredentialDeploymentId, active.Placement.CredentialDeploymentId);
    }

    [Fact]
    public async Task Policy_archive_placement_fences_and_notifications_abort_together()
    {
        await using var host = await setup.StartAsync(failPolicy: true);
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var storage = await BackupTestSetup.StorageAsync(client);
        var destination = await client.ConnectAsync(storage);
        await using var scope = host.Services.CreateAsyncScope();
        var provider = host.Services.GetRequiredService<TestBackupProvider>();
        var sourceId = Id();
        await setup.SeedSourceAsync(
            scope.ServiceProvider,
            storage,
            ResourceTypeId.Create(provider.ResourceType),
            sourceId,
            Id());
        var outbox = mongo.Database.GetCollection<OutboxMessage>("OutboxMessages");
        var baseline = await outbox.CountDocumentsAsync(_ => true);

        using var response = await client.PostPolicyAsync(BackupRequests.Policy(sourceId, destination.Name));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(
            0,
            await mongo.Database.GetCollection<BackupPolicy>("BackupPolicies").CountDocumentsAsync(_ => true));
        Assert.Equal(
            0,
            await mongo.Database.GetCollection<BackupArchive>("BackupArchives").CountDocumentsAsync(_ => true));
        var retained = await mongo.Database
            .GetCollection<BackupDestination>("BackupDestinations")
            .Find(value => value.Id == destination.Id)
            .SingleAsync();
        Assert.Equal(0, retained.ReferenceFence);
        Assert.Equal(
            0,
            await mongo.Database
                .GetCollection<ResourceDeployment>("ResourceDeployments")
                .CountDocumentsAsync(value => value.ResourceType == BackupResourceTypes.Destination.Value));
        Assert.Equal(baseline, await outbox.CountDocumentsAsync(_ => true));
        Assert.Equal(0, provider.ApplyCount);
    }

    private static string Id() => ObjectId.GenerateNewId().ToString();
}
