// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Backups.Application.Configuration;
using Pole.Features.Backups.Application.Operations;
using Pole.Features.Backups.Contracts;
using Pole.Features.Backups.Domain;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.StorageProfiles.Domain;
using Pole.Features.StorageProfiles.Primitives;
using Pole.Platform.Hosting;
using Pole.Testing;
using Pole.Workloads;
using Xunit;

namespace Pole.Features.Backups.Tests.Integration;

/// <summary>A restore creates a new placement, so it selects profiles that are available now.</summary>
[Collection("backup-mongo")]
public sealed class BackupRestoreProfileTests(
    MongoReplicaSetFixture mongo
) : IAsyncLifetime
{
    private const string Route = "/api/v1/backups";
    private const string Target = TestPlatformDefaults.DeploymentTargetId;
    private readonly BackupTestSetup setup = new(mongo);

    public Task InitializeAsync() => mongo.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    public enum Original { Available, Deleted, Disabled, ClosedToTheTenant }

    [Theory]
    [InlineData(Original.Available)]
    [InlineData(Original.Deleted)]
    [InlineData(Original.Disabled)]
    [InlineData(Original.ClosedToTheTenant)]
    public async Task Restore_uses_the_original_profiles_only_while_they_are_available(Original original)
    {
        await using var host = await setup.StartAsync();
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var archive = await ArchiveAsync(host, client);
        var compute = await AddComputeAsync(cpuMillis: 100);
        var storage = await AddStorageAsync();
        await ChangeOriginalsAsync(archive, original);

        using var unchosen = await RestoreAsync(client, archive, "without", null, null);
        using var oneChosen = await RestoreAsync(client, archive, "compute-only", compute, null);
        using var chosen = await RestoreAsync(client, archive, "with", compute, storage);

        Assert.Equal(HttpStatusCode.Accepted, chosen.StatusCode);
        await ExecuteAsync(host, chosen);
        AssertRestoredWith(host, compute, storage);
        if (original == Original.Available)
        {
            Assert.Equal(HttpStatusCode.Accepted, unchosen.StatusCode);
            Assert.Equal(HttpStatusCode.Accepted, oneChosen.StatusCode);
            await ExecuteAsync(host, unchosen);
            AssertRestoredWith(host, archive.ComputeProfile.Id, archive.StorageProfile.Id);
            return;
        }

        await AssertChoiceRequiredAsync(unchosen, compute: true, storage: true);
        await AssertChoiceRequiredAsync(oneChosen, compute: false, storage: true);
        Assert.Equal(1, await Operations.CountDocumentsAsync(Builders<BackupOperation>.Filter.Empty));
    }

    [Fact]
    public async Task Archive_still_describes_the_original_profiles_after_they_are_deleted()
    {
        await using var host = await setup.StartAsync();
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var created = await ArchiveAsync(host, client);
        await ChangeOriginalsAsync(created, Original.Deleted);

        var archive = Assert.Single((await client.GetFromJsonAsync<BackupArchiveDto[]>(Route + "/archives"))!);

        Assert.Equal(
            created.ComputeProfile with { Name = "Database", CpuMillis = 250, MemoryMi = 256 },
            archive.ComputeProfile);
        Assert.Equal(
            created.StorageProfile with { Name = "Disk", MediaType = "SSD", PerformanceTier = "Standard" },
            archive.StorageProfile);
    }

    [Fact]
    public async Task Chosen_profile_that_the_restored_service_cannot_use_is_rejected_at_once()
    {
        await using var host = await setup.StartAsync();
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var archive = await ArchiveAsync(host, client);
        var runtimeClass = await AddComputeAsync(runtimeClassName: "kata");
        var disabled = await AddComputeAsync(isEnabled: false);
        var small = await AddStorageAsync(maxSizeGb: archive.StorageGiB - 1);

        using var missing = await RestoreAsync(client, archive, "missing", null, ObjectId.GenerateNewId().ToString());
        using var unavailable = await RestoreAsync(client, archive, "disabled", disabled, null);
        using var tooSmall = await RestoreAsync(client, archive, "small", null, small);
        using var unsupported = await RestoreAsync(client, archive, "runtime", runtimeClass, null);
        using var malformed = await RestoreAsync(client, archive, "malformed", "gold", null);

        Assert.Equal("storage-profiles.not-found", await CodeAsync(missing));
        Assert.Equal("compute-profiles.unavailable", await CodeAsync(unavailable));
        Assert.Equal("storage-profiles.size-not-allowed", await CodeAsync(tooSmall));
        Assert.Equal("backups.restore-runtime-class-unsupported", await CodeAsync(unsupported));
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal(0, await Operations.CountDocumentsAsync(Builders<BackupOperation>.Filter.Empty));
    }

    [Fact]
    public async Task Size_outside_the_limits_of_the_original_profile_does_not_ask_for_another_profile()
    {
        await using var host = await setup.StartAsync();
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var archive = await ArchiveAsync(host, client);

        using var response = await RestoreAsync(client, archive, "large", null, null, storageGiB: 101);

        Assert.Equal("storage-profiles.size-not-allowed", await CodeAsync(response));
    }

    [Fact]
    public async Task Repeated_key_with_other_profiles_is_a_different_command()
    {
        await using var host = await setup.StartAsync();
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var archive = await ArchiveAsync(host, client);
        var compute = await AddComputeAsync();
        var storage = await AddStorageAsync();

        using var first = await RestoreAsync(client, archive, "once", compute, null);
        using var repeated = await RestoreAsync(client, archive, "once", compute, null);
        using var otherCompute = await RestoreAsync(client, archive, "once", null, null);
        using var otherStorage = await RestoreAsync(client, archive, "once", compute, storage);

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(await IdAsync(first), await IdAsync(repeated));
        Assert.Equal(HttpStatusCode.Conflict, otherCompute.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, otherStorage.StatusCode);
    }

    /// <summary>The newer attempt takes the quota reservation of the older one, which is then refused.</summary>
    [Fact]
    public async Task An_attempt_that_lost_its_lease_cannot_end_the_restore_of_the_newer_attempt()
    {
        await using var host = await setup.StartAsync();
        using var client = BackupTestSetup.Client(host, TestPlatformDefaults.TenantId);
        var archive = await ArchiveAsync(host, client);
        using var accepted = await RestoreAsync(client, archive, "retried", null, null);
        var id = await IdAsync(accepted);
        var provider = host.Services.GetRequiredService<TestBackupProvider>();
        provider.CreateTarget = async (_, ct) =>
        {
            var claimed = await Operations.Find(operation => operation.Id == id).SingleAsync(ct);
            var expired = claimed.Claim(new BackupLease("expired", DateTime.UtcNow.AddMinutes(-1)));
            await Operations.UpdateOneAsync(
                operation => operation.Id == id,
                Builders<BackupOperation>.Update.Set(operation => operation.Work, expired.Work),
                cancellationToken: ct);
            provider.CreateTarget = null;
            await ExecuteAsync(host, id);
            return new BackupRestoreQuotaRejected();
        };

        await ExecuteAsync(host, id);

        var operation = await Operations.Find(item => item.Id == id).SingleAsync();
        Assert.Equal(BackupOperationState.Succeeded, operation.State);
        Assert.Null(operation.FailureCode);
    }

    private IMongoCollection<BackupOperation> Operations =>
        mongo.Database.GetCollection<BackupOperation>("BackupOperations");

    private IMongoCollection<ComputeProfile> ComputeProfiles =>
        mongo.Database.GetCollection<ComputeProfile>("ComputeProfiles");

    private IMongoCollection<StorageProfile> StorageProfiles =>
        mongo.Database.GetCollection<StorageProfile>("StorageProfiles");

    private async Task<BackupArchiveDto> ArchiveAsync(FeatureTestHost host, HttpClient client)
    {
        var input = await BackupTestSetup.StorageAsync(client);
        using var destinationResponse = await client.PostAsJsonAsync(Route + "/destinations", input);
        destinationResponse.EnsureSuccessStatusCode();
        var destination = (await destinationResponse.Content.ReadFromJsonAsync<BackupDestinationDto>())!;
        var sourceId = ObjectId.GenerateNewId().ToString();
        await using (var scope = host.Services.CreateAsyncScope())
            await setup.SeedSourceAsync(
                scope.ServiceProvider,
                input,
                ResourceTypeId.Create(TestBackupSource.Type),
                sourceId,
                ObjectId.GenerateNewId().ToString());
        using var policy = await client.PostAsJsonAsync(
            Route + "/policies",
            new BackupPolicyInput("daily", TestBackupSource.Type, sourceId, destination.Id, "0 2 * * *", false, 30));
        policy.EnsureSuccessStatusCode();
        host.Services.GetRequiredService<TestBackupProvider>().Catalog =
            [new("copy", DateTimeOffset.UtcNow.AddDays(-1))];
        return Assert.Single((await client.GetFromJsonAsync<BackupArchiveDto[]>(Route + "/archives"))!);
    }

    private async Task ChangeOriginalsAsync(BackupArchiveDto archive, Original original)
    {
        var compute = await ComputeProfiles.Find(profile => profile.Id == archive.ComputeProfile.Id).SingleAsync();
        var storage = await StorageProfiles.Find(profile => profile.Id == archive.StorageProfile.Id).SingleAsync();
        string[] otherTenant = [ObjectId.GenerateNewId().ToString()];
        switch (original)
        {
            case Original.Available:
                return;
            case Original.Deleted:
                await ComputeProfiles.DeleteOneAsync(profile => profile.Id == compute.Id);
                await StorageProfiles.DeleteOneAsync(profile => profile.Id == storage.Id);
                return;
            case Original.Disabled:
                compute = compute with { IsEnabled = false };
                storage = storage with { IsEnabled = false };
                break;
            case Original.ClosedToTheTenant:
                compute = compute with { TenantAccess = SelectedTenantsComputeProfileAccess.Create(otherTenant) };
                storage = storage with
                {
                    TenantAccess = StorageProfileTenantAccess.Create(
                        StorageProfileTenantAccessMode.SelectedTenants,
                        otherTenant)
                };
                break;
        }

        await ComputeProfiles.ReplaceOneAsync(profile => profile.Id == compute.Id, compute);
        await StorageProfiles.ReplaceOneAsync(profile => profile.Id == storage.Id, storage);
    }

    private async Task<string> AddComputeAsync(
        long cpuMillis = 250,
        bool isEnabled = true,
        string? runtimeClassName = null)
    {
        var id = ObjectId.GenerateNewId().ToString();
        await ComputeProfiles.InsertOneAsync(
            ComputeProfileFactory.Create(
                "other-" + id,
                "Other",
                "",
                ComputeProfileResourceRequirements.Create(
                    ComputeProfileResourceQuantity.Create(cpuMillis, 128),
                    ComputeProfileResourceQuantity.Create(500, 512)),
                ComputeArchitecture.Any,
                [],
                [ResourceTypeId.Create(TestBackupSource.Type)],
                AllTenantsComputeProfileAccess.Create(),
                [ComputeProfileTargetMapping.Create(Target, runtimeClassName: runtimeClassName)],
                isEnabled,
                false,
                new ComputeProfileFactory.CreateOptions(id, DateTime.UtcNow)));
        return id;
    }

    private async Task<string> AddStorageAsync(int maxSizeGb = 100)
    {
        var id = ObjectId.GenerateNewId().ToString();
        await StorageProfiles.InsertOneAsync(
            StorageProfileFactory.Create(
                "other-" + id,
                "Other",
                "",
                StorageMediaType.HDD,
                StoragePerformanceTier.Bulk,
                true,
                false,
                [StorageProfileTargetMapping.Create(Target, "standard")],
                [ResourceTypeId.Create(TestBackupSource.Type)],
                StorageProfileTenantAccess.Create(StorageProfileTenantAccessMode.AllTenants, []),
                StorageProfileSizeLimits.Create(1, maxSizeGb),
                StorageProfileFactory.DefaultOptions with { Id = id }));
        return id;
    }

    private static Task<HttpResponseMessage> RestoreAsync(
        HttpClient client,
        BackupArchiveDto archive,
        string key,
        string? computeProfileId,
        string? storageProfileId,
        int? storageGiB = null) => client.PostAsJsonAsync(
        Route + "/archives/" + archive.Id + "/restores",
        new
        {
            idempotencyKey = key,
            name = "restored-" + key,
            backupId = "copy",
            confirmed = true,
            storageGiB,
            computeProfileId,
            storageProfileId,
        });

    private static async Task ExecuteAsync(FeatureTestHost host, HttpResponseMessage accepted) =>
        await ExecuteAsync(host, await IdAsync(accepted));

    private static async Task ExecuteAsync(FeatureTestHost host, string operationId)
    {
        await using var scope = host.Services.CreateAsyncScope();
        Assert.True(
            await scope.ServiceProvider
                .GetRequiredService<ExecuteBackupOperation>()
                .ExecuteAsync(TestPlatformDefaults.TenantId, operationId, default));
    }

    private static void AssertRestoredWith(
        FeatureTestHost host,
        string computeProfileId,
        string storageProfileId)
    {
        var resource = host.Services.GetRequiredService<TestBackupProvider>().RestoreResource!;
        Assert.Equal((computeProfileId, storageProfileId), (resource.ComputeProfileId, resource.StorageProfileId));
    }

    private static async Task AssertChoiceRequiredAsync(
        HttpResponseMessage response,
        bool compute,
        bool storage)
    {
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("backups.restore-profile-required", problem.GetProperty("code").GetString());
        Assert.Equal(compute, problem.GetProperty("computeProfile").GetBoolean());
        Assert.Equal(storage, problem.GetProperty("storageProfile").GetBoolean());
    }

    private static async Task<string?> CodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString();

    private static async Task<string> IdAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<BackupOperationDto>())!.Id;
}
