// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Audit.Application;
using Pole.Features.DeploymentTargets.Application;
using Pole.Features.DeploymentTargets.Application.Catalog;
using Pole.Features.DeploymentTargets.Application.Common;
using Pole.Features.DeploymentTargets.Application.References;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.DeploymentTargets.Domain;
using Pole.Features.DeploymentTargets.Migrations;
using Pole.Features.Outbox.Application;
using Pole.Features.ResourceDeployments.Application.Admission;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.StorageProfiles.Application;
using Pole.Features.StorageProfiles.Application.Catalog;
using Pole.Features.StorageProfiles.Application.Common;
using Pole.Features.StorageProfiles.Domain;
using Pole.Tests.Integration.DeploymentTargets;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.StorageProfiles;

/// <summary>A deployment target cannot disappear while a storage profile maps it.</summary>
[Collection(IntegrationTestCollection.Global3)]
public sealed class StorageProfileTargetReferenceTests(
    MongoReplicaSetFixture fixture
) : MongoIntegrationTestBase(fixture)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly SignalingClock _clock = new();
    private Func<Task> _afterReferencesChanged = () => Task.CompletedTask;
    private Func<Task> _beforeDeletionChecksReferences = () => Task.CompletedTask;
    private ServiceProvider _provider = null!;
    private AsyncServiceScope _scope;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await new DeploymentTargetReferenceMigration().Up(Fixture.Database);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Fixture.Client);
        services.AddSingleton(Fixture.Database);
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton<MongoRunTransaction>();
        services.AddSingleton(DbContext.ResourceDeployments);
        services.AddSingleton<MongoEnsureProfileUnreferenced>();
        services.AddSingleton<EnsureStorageProfileUnreferenced>(provider =>
            provider.GetRequiredService<MongoEnsureProfileUnreferenced>().StorageAsync);
        services.AddSingleton<MongoEnsureProfileTargetsUnreferenced>();
        services.AddSingleton<EnsureStorageProfileTargetsUnreferenced>(provider =>
            provider.GetRequiredService<MongoEnsureProfileTargetsUnreferenced>().StorageAsync);
        services.AddOutboxPersistence();
        services.AddAuditFeature(new ConfigurationBuilder().Build());
        services.AddDeploymentTargetPersistence();
        services.AddStorageProfilePersistence();

        // The real capabilities, with a point where a race test can hold them.
        services.AddScoped<ApplyDeploymentTargetReferenceChanges>(provider => async (
            request, session,
            ct) =>
        {
            var outcome = await provider.GetRequiredService<MongoApplyDeploymentTargetReferenceChanges>()
                .InvokeAsync(request, session, ct);
            await _afterReferencesChanged();
            return outcome;
        });
        services.AddScoped<EnsureNoDeploymentTargetReferences>(provider => async (targetId, ct) =>
        {
            await _beforeDeletionChecksReferences();
            return await provider.GetRequiredService<MongoEnsureNoDeploymentTargetReferences>()
                .InvokeAsync(targetId, ct);
        });
        _provider = services.BuildServiceProvider(validateScopes: true);
        _scope = _provider.CreateAsyncScope();
    }

    public override async Task DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _provider.DisposeAsync();
        await base.DisposeAsync();
    }

    [Fact]
    public async Task A_mapped_target_can_be_deleted_only_after_its_mapping_is_removed()
    {
        var kept = await InsertTargetAsync();
        var mapped = await InsertTargetAsync();
        var profile = await CreateAsync(kept.Id, mapped.Id);

        Assert.IsType<DeploymentTargetHasDurableReferences>(await DeletionErrorAsync(mapped.Id));
        await AssertReferencesAsync(profile.Id, kept.Id, mapped.Id);

        // The refused deletion leaves the target marked, and the mapping can still be removed.
        profile = Assert.IsType<StorageProfile>((await UpdateAsync(profile, kept.Id)).Value);
        await AssertReferencesAsync(profile.Id, kept.Id);
        Assert.IsType<DeploymentTargetDeleted>((await DeleteTargetAsync(mapped.Id)).Value);
        Assert.IsType<DeploymentTargetHasDurableReferences>(await DeletionErrorAsync(kept.Id));
    }

    [Fact]
    public async Task A_mapped_target_can_be_deleted_after_its_profile_is_deleted()
    {
        var target = await InsertTargetAsync();
        var profile = await CreateAsync(target.Id);
        var delete = Service<DeleteStorageProfile>();

        Assert.IsType<StorageProfileRevisionConflict>(
            (await delete(profile.Id, profile.Revision + 1, TestAuditActors.User)).Value);
        await AssertReferencesAsync(profile.Id, target.Id);

        Assert.IsType<StorageProfileDeleted>((await delete(profile.Id, profile.Revision, TestAuditActors.User)).Value);
        await AssertReferencesAsync(profile.Id);
        Assert.IsType<DeploymentTargetDeleted>((await DeleteTargetAsync(target.Id)).Value);
    }

    [Fact]
    public async Task An_update_that_swaps_mappings_changes_both_references_or_nothing()
    {
        var first = await InsertTargetAsync();
        var second = await InsertTargetAsync();
        var disabled = await InsertTargetAsync(target => target with { Enabled = false });
        var profile = await CreateAsync(first.Id);

        var refused = Assert.IsType<DeploymentTargetReferenceChangeRejected>(
            (await UpdateAsync(profile, disabled.Id)).Value);

        Assert.Equal(new DeploymentTargetReferenceOwner("storage-profile", profile.Id), refused.Owner);
        await AssertReferencesAsync(profile.Id, first.Id);
        Assert.Equal([first.Id], await StoredTargetsAsync(profile.Id));

        profile = Assert.IsType<StorageProfile>((await UpdateAsync(profile, second.Id)).Value);
        await AssertReferencesAsync(profile.Id, second.Id);
        Assert.Equal([second.Id], await StoredTargetsAsync(profile.Id));
        Assert.IsType<DeploymentTargetDeleted>((await DeleteTargetAsync(first.Id)).Value);
    }

    [Fact]
    public async Task A_stale_update_keeps_the_references_of_the_stored_profile()
    {
        var first = await InsertTargetAsync();
        var second = await InsertTargetAsync();
        var stale = await CreateAsync(first.Id);
        Assert.IsType<StorageProfile>((await UpdateAsync(stale, first.Id)).Value);

        Assert.IsType<StorageProfileRevisionConflict>((await UpdateAsync(stale, second.Id)).Value);

        await AssertReferencesAsync(stale.Id, first.Id);
    }

    [Fact]
    public async Task An_update_keeps_mappings_to_targets_that_no_longer_admit_new_ones()
    {
        var disabled = await InsertTargetAsync();
        var deleting = await InsertTargetAsync();
        var added = await InsertTargetAsync();
        var profile = await CreateAsync(disabled.Id, deleting.Id);
        await DbContext.DeploymentTargets.UpdateOneAsync(
            target => target.Id == disabled.Id,
            Builders<DeploymentTarget>.Update
                .Set(target => target.Enabled, false)
                .Set(target => target.AcceptsWorkloads, false));
        Assert.IsType<DeploymentTargetHasDurableReferences>(await DeletionErrorAsync(deleting.Id));

        profile = Assert.IsType<StorageProfile>((await UpdateAsync(profile, disabled.Id, deleting.Id, added.Id)).Value);

        await AssertReferencesAsync(profile.Id, disabled.Id, deleting.Id, added.Id);
    }

    [Theory]
    [InlineData("does not accept workloads", true)]
    [InlineData("has no network policy attestation", true)]
    [InlineData("is disabled", false)]
    [InlineData("is marked for deletion", false)]
    public async Task A_new_profile_can_map_every_enabled_target_that_is_not_being_deleted(string state, bool accepted)
    {
        var target = await InsertTargetAsync(
            target => state switch
            {
                "does not accept workloads" => target with { AcceptsWorkloads = false },
                "is disabled" => target with { Enabled = false },
                "is marked for deletion" => target with { DeletionRequestedAtUtc = target.UpdatedAtUtc },
                _ => target,
            },
            attested: state != "has no network policy attestation");
        var profile = Profile(target.Id);

        var created = await Service<PersistCreatedStorageProfile>()(profile, TestAuditActors.User);

        if (accepted)
        {
            Assert.IsType<StorageProfile>(created.Value);
            await AssertReferencesAsync(profile.Id, target.Id);
            return;
        }

        Assert.IsType<DeploymentTargetReferenceChangeRejected>(created.Value);
        await AssertNothingWasSavedAsync(profile.Id);
    }

    [Fact]
    public async Task A_profile_that_is_saved_during_a_deletion_stops_the_deletion()
    {
        var target = await InsertTargetAsync();
        var profile = Profile(target.Id);
        var referenced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _afterReferencesChanged = () =>
        {
            referenced.TrySetResult();
            return release.Task.WaitAsync(Timeout);
        };

        var creation = Service<PersistCreatedStorageProfile>()(profile, TestAuditActors.User);
        Task<DeleteDeploymentTargetPersistenceOutcome> deletion;
        try
        {
            await referenced.Task.WaitAsync(Timeout);
            var deletionRead = _clock.NextReadAsync();
            deletion = DeleteTargetAsync(target.Id);
            await deletionRead.WaitAsync(Timeout);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.IsType<StorageProfile>((await creation.WaitAsync(Timeout)).Value);
        Assert.IsType<DeploymentTargetRevisionConflict>(
            Assert.IsType<DeleteDeploymentTargetError>((await deletion.WaitAsync(Timeout)).Value).Value);
        Assert.IsType<DeploymentTargetHasDurableReferences>(await DeletionErrorAsync(target.Id));
        await AssertReferencesAsync(profile.Id, target.Id);
    }

    [Fact]
    public async Task A_deletion_that_started_first_refuses_the_profile()
    {
        var target = await InsertTargetAsync();
        var other = await InsertTargetAsync();
        var existing = await CreateAsync(other.Id);
        var profile = Profile(target.Id);
        var marked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _beforeDeletionChecksReferences = () =>
        {
            marked.TrySetResult();
            return release.Task.WaitAsync(Timeout);
        };

        var deletion = DeleteTargetAsync(target.Id);
        try
        {
            await marked.Task.WaitAsync(Timeout);
            Assert.IsType<DeploymentTargetReferenceChangeRejected>(
                (await Service<PersistCreatedStorageProfile>()(profile, TestAuditActors.User)).Value);
            Assert.IsType<DeploymentTargetReferenceChangeRejected>(
                (await UpdateAsync(existing, other.Id, target.Id)).Value);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.IsType<DeploymentTargetDeleted>((await deletion.WaitAsync(Timeout)).Value);
        await AssertNothingWasSavedAsync(profile.Id);
        await AssertReferencesAsync(existing.Id, other.Id);
        Assert.Equal([other.Id], await StoredTargetsAsync(existing.Id));
    }

    private T Service<T>()
        where T : notnull => _scope.ServiceProvider.GetRequiredService<T>();

    private async Task<StorageProfile> CreateAsync(params string[] targetIds) => Assert.IsType<StorageProfile>(
        (await Service<PersistCreatedStorageProfile>()(Profile(targetIds), TestAuditActors.User)).Value);

    private Task<PersistUpdatedStorageProfileOutcome> UpdateAsync(StorageProfile profile, params string[] targetIds) =>
        Service<PersistUpdatedStorageProfile>()(
            profile,
            profile.Reconfigure(
                profile.DisplayName + " changed",
                profile.Description,
                profile.IsEnabled,
                profile.IsDefault,
                Mappings(targetIds),
                profile.AllowedResourceTypes.Select(ResourceTypeId.Create),
                profile.TenantAccess,
                profile.SizeLimits,
                profile.UpdatedAtUtc.AddSeconds(1)),
            TestAuditActors.User);

    private Task<DeleteDeploymentTargetPersistenceOutcome> DeleteTargetAsync(string targetId) =>
        Service<DeleteDeploymentTarget>()(targetId, TestAuditActors.User);

    private async Task<object?> DeletionErrorAsync(string targetId) =>
        Assert.IsType<DeleteDeploymentTargetError>((await DeleteTargetAsync(targetId)).Value).Value;

    private async Task<DeploymentTarget> InsertTargetAsync(
        Func<DeploymentTarget, DeploymentTarget>? change = null,
        bool attested = true)
    {
        const long connectionVersion = 1;
        var id = ObjectId.GenerateNewId().ToString();
        var now = DateTime.UtcNow;
        var target = DeploymentTargetFactory.Create(
            "target-" + id,
            "Storage profile target",
            $"kubernetes:kube-system:{id}",
            DeploymentTargetConnectionFactory.CreateInCluster(connectionVersion),
            DeploymentTargetHealth.Healthy(connectionVersion, now),
            DeploymentTargetCapabilities.Unknown(connectionVersion),
            DeploymentTargetTestData.CreateWorkloadConfiguration(),
            enabled: true,
            acceptsWorkloads: true,
            new DeploymentTargetFactory.CreateOptions(id, now));
        if (attested)
            target = target.AttestForTests();
        target = change?.Invoke(target) ?? target;
        await DbContext.DeploymentTargets.InsertOneAsync(target);
        return target;
    }

    private async Task<string[]> StoredTargetsAsync(string profileId) =>
    [
        .. (await DbContext.StorageProfiles.Find(profile => profile.Id == profileId).SingleAsync()).TargetMappings
        .Select(mapping => mapping.DeploymentTargetId),
    ];

    private async Task AssertReferencesAsync(string profileId, params string[] targetIds)
    {
        var references = await DbContext.DeploymentTargetReferences
            .Find(reference => reference.OwnerType == "storage-profile" && reference.OwnerId == profileId)
            .ToListAsync();
        Assert.Equal(
            targetIds.Order(StringComparer.Ordinal),
            references.Select(reference => reference.DeploymentTargetId).Order(StringComparer.Ordinal));
    }

    private async Task AssertNothingWasSavedAsync(string profileId)
    {
        await AssertReferencesAsync(profileId);
        Assert.False(await DbContext.StorageProfiles.Find(profile => profile.Id == profileId).AnyAsync());
        Assert.False(
            await DbContext.OutboxMessages.Find(message => message.PayloadJson.Contains(profileId)).AnyAsync());
    }

    private static StorageProfileTargetMapping[] Mappings(string[] targetIds) =>
    [
        .. targetIds.Select(targetId => StorageProfileTargetMapping.Create(targetId, "standard"))
    ];

    private static StorageProfile Profile(params string[] targetIds)
    {
        var id = ObjectId.GenerateNewId().ToString();
        return StorageProfileFactory.Create(
            "storage-" + id,
            "Storage",
            "Target reference test profile",
            StorageMediaType.SSD,
            StoragePerformanceTier.Standard,
            isEnabled: true,
            isDefault: false,
            Mappings(targetIds),
            [ResourceTypeId.Create("third-party/widget")],
            StorageProfileTenantAccess.Create(StorageProfileTenantAccessMode.AllTenants, []),
            sizeLimits: null,
            StorageProfileFactory.DefaultOptions with { Id = id });
    }

    /// <summary>The system clock, which reports when the next reader asks for the time.</summary>
    private sealed class SignalingClock : TimeProvider
    {
        private TaskCompletionSource? _read;

        public Task NextReadAsync()
        {
            var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _read, read);
            return read.Task;
        }

        public override DateTimeOffset GetUtcNow()
        {
            Volatile.Read(ref _read)?.TrySetResult();
            return base.GetUtcNow();
        }
    }
}
