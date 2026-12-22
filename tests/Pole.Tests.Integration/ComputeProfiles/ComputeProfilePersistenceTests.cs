// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using Pole.Features.ComputeProfiles.Application.Catalog;
using Pole.Features.ComputeProfiles.Application.Common;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.ComputeProfiles.Migrations;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.DeploymentTargets.Domain;
using Pole.Features.DeploymentTargets.Migrations;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Migrations;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.ComputeProfiles;

[Collection(IntegrationTestCollection.Global3)]
public sealed class ComputeProfilePersistenceTests(
    MongoReplicaSetFixture fixture
) : MongoIntegrationTestBase(fixture)
{
    public override Task InitializeAsync() => base.InitializeAsync();

    public override Task DisposeAsync() => base.DisposeAsync();

    [Fact]
    public async Task Create_promotes_one_default_and_registers_target_references()
    {
        await PrepareDatabaseAsync();
        var firstTarget = ComputeProfileTestData.CreateTarget();
        var secondTarget = ComputeProfileTestData.CreateTarget();
        await Fixture.DbContext.DeploymentTargets.InsertManyAsync([firstTarget, secondTarget]);
        using var host = new ComputeProfilePersistenceTestHost(Fixture);
        var persist = host.GetRequiredService<PersistCreatedComputeProfile>();
        var first = ComputeProfileTestData.CreateProfile(firstTarget.Id, isDefault: true, displayName: "First default");
        var second = ComputeProfileTestData.CreateProfile(
            secondTarget.Id,
            isDefault: true,
            displayName: "Second default");

        Assert.IsType<ComputeProfile>((await persist(first, TestAuditActors.User)).Value);
        Assert.IsType<ComputeProfile>((await persist(second, TestAuditActors.User)).Value);

        var persisted = await Fixture.Database
            .GetCollection<ComputeProfile>("ComputeProfiles")
            .Find(AllComputeProfiles())
            .ToListAsync();
        var oldDefault = Assert.Single(persisted, profile => profile.Id == first.Id);
        var currentDefault = Assert.Single(persisted, profile => profile.Id == second.Id);
        Assert.False(oldDefault.IsDefault);
        Assert.Equal(2, oldDefault.Revision);
        Assert.True(currentDefault.IsDefault);
        Assert.Equal(1, currentDefault.Revision);

        var references
            = await Fixture.DbContext.DeploymentTargetReferences.Find(ComputeProfileReferences()).ToListAsync();
        Assert.Equal(2, references.Count);
        Assert.Contains(
            references,
            reference => reference.DeploymentTargetId == firstTarget.Id && reference.OwnerId == first.Id);
        Assert.Contains(
            references,
            reference => reference.DeploymentTargetId == secondTarget.Id && reference.OwnerId == second.Id);
    }

    [Fact]
    public async Task Update_diffs_target_references_and_rejects_stale_revision()
    {
        await PrepareDatabaseAsync();
        var firstTarget = ComputeProfileTestData.CreateTarget();
        var secondTarget = ComputeProfileTestData.CreateTarget();
        await Fixture.DbContext.DeploymentTargets.InsertManyAsync([firstTarget, secondTarget]);
        using var host = new ComputeProfilePersistenceTestHost(Fixture);
        var create = host.GetRequiredService<PersistCreatedComputeProfile>();
        var update = host.GetRequiredService<PersistUpdatedComputeProfile>();
        var currentOutcome = await create(ComputeProfileTestData.CreateProfile(firstTarget.Id), TestAuditActors.User);
        var current = Assert.IsType<ComputeProfile>(currentOutcome.Value);
        var replacement = Reconfigure(current, "Moved", secondTarget.Id);

        var updatedOutcome = await update(current, replacement, TestAuditActors.User);
        var updated = Assert.IsType<ComputeProfile>(updatedOutcome.Value);

        var references = await Fixture.DbContext
            .DeploymentTargetReferences
            .Find(ComputeProfileReferences(current.Id))
            .ToListAsync();
        var reference = Assert.Single(references);
        Assert.Equal(secondTarget.Id, reference.DeploymentTargetId);

        var staleReplacement = Reconfigure(current, "Stale", secondTarget.Id);
        var stale = await update(current, staleReplacement, TestAuditActors.User);
        Assert.IsType<ComputeProfileRevisionConflict>(stale.Value);
        var persisted = await Fixture.Database
            .GetCollection<ComputeProfile>("ComputeProfiles")
            .Find(ComputeProfileById(current.Id))
            .SingleAsync();
        Assert.Equal(updated.Revision, persisted.Revision);
        Assert.Equal("Moved", persisted.Description);
    }

    [Fact]
    public async Task Update_removes_a_mapping_only_when_no_placement_uses_the_profile_on_that_target()
    {
        await PrepareDatabaseAsync();
        var firstTarget = ComputeProfileTestData.CreateTarget();
        var secondTarget = ComputeProfileTestData.CreateTarget();
        await Fixture.DbContext.DeploymentTargets.InsertManyAsync([firstTarget, secondTarget]);
        using var host = new ComputeProfilePersistenceTestHost(Fixture);
        var update = host.GetRequiredService<PersistUpdatedComputeProfile>();
        var current = Assert.IsType<ComputeProfile>(
            (await host.GetRequiredService<PersistCreatedComputeProfile>()(
                ComputeProfileTestData.CreateProfile(firstTarget.Id),
                TestAuditActors.User)).Value);
        var both = Assert.IsType<ComputeProfile>(
            (await update(
                current,
                Reconfigure(current, "Both targets", firstTarget.Id, secondTarget.Id),
                TestAuditActors.User)).Value);
        await Deployments.InsertOneAsync(Placement(both.Id, firstTarget.Id));

        var used = await update(both, Reconfigure(both, "Used", secondTarget.Id), TestAuditActors.User);

        var referenced = Assert.IsType<ComputeProfileTargetsReferenced>(used.Value);
        Assert.Equal(both.Id, referenced.ComputeProfileId);
        Assert.Equal([firstTarget.Id], referenced.DeploymentTargetIds);
        Assert.Equal(2, await CountReferencesAsync(both.Id));

        var unused = await update(both, Reconfigure(both, "Unused", firstTarget.Id), TestAuditActors.User);

        var updated = Assert.IsType<ComputeProfile>(unused.Value);
        Assert.Equal(firstTarget.Id, Assert.Single(updated.TargetMappings).DeploymentTargetId);
        Assert.Equal(1, await CountReferencesAsync(both.Id));
    }

    [Fact]
    public async Task Mapping_removal_racing_a_new_placement_never_leaves_the_placement_without_its_mapping()
    {
        await PrepareDatabaseAsync();
        var firstTarget = ComputeProfileTestData.CreateTarget();
        var secondTarget = ComputeProfileTestData.CreateTarget();
        await Fixture.DbContext.DeploymentTargets.InsertManyAsync([firstTarget, secondTarget]);
        using var host = new ComputeProfilePersistenceTestHost(Fixture);
        var update = host.GetRequiredService<PersistUpdatedComputeProfile>();
        var fence = host.GetRequiredService<FenceResolvedComputeProfiles>();
        var current = Assert.IsType<ComputeProfile>(
            (await host.GetRequiredService<PersistCreatedComputeProfile>()(
                ComputeProfileTestData.CreateProfile(firstTarget.Id),
                TestAuditActors.User)).Value);
        var admitted = new ComputeProfileResolutionFenceRequest(
            current.Id,
            current.Revision,
            firstTarget.Id,
            ComputeProfileTestData.TenantId,
            ResourceTypeId.Create("pole/web-service"));

        // The placement transaction is open while the removal starts, and commits first.
        using (var session = await Fixture.DbContext.Client.StartSessionAsync())
        {
            session.StartTransaction();
            Assert.IsType<ComputeProfilesFenced>((await fence([admitted], session)).Value);
            await Deployments.InsertOneAsync(session, Placement(current.Id, firstTarget.Id));
            var removal = Task.Run(() =>
                update(current, Reconfigure(current, "Moved", secondTarget.Id), TestAuditActors.User));
            await Task.WhenAny(removal, Task.Delay(TimeSpan.FromMilliseconds(200)));
            await session.CommitTransactionAsync();
            Assert.True((await removal).Value is ComputeProfileTargetsReferenced or ComputeProfileRevisionConflict);
        }

        var profiles = Fixture.Database.GetCollection<ComputeProfile>("ComputeProfiles");
        var fenced = await profiles.Find(ComputeProfileById(current.Id)).SingleAsync();
        Assert.Equal(firstTarget.Id, Assert.Single(fenced.TargetMappings).DeploymentTargetId);

        // The removal commits first, so the placement that was admitted before it is rejected.
        await Deployments.DeleteManyAsync(Builders<BsonDocument>.Filter.Empty);
        Assert.IsType<ComputeProfile>(
            (await update(fenced, Reconfigure(fenced, "Moved", secondTarget.Id), TestAuditActors.User)).Value);
        using var late = await Fixture.DbContext.Client.StartSessionAsync();
        late.StartTransaction();
        Assert.IsType<ComputeProfileResolutionFenceRejected>((await fence([admitted], late)).Value);
        await late.AbortTransactionAsync();
    }

    [Fact]
    public async Task Update_refuses_a_replacement_that_changes_a_fixed_value()
    {
        await PrepareDatabaseAsync();
        using var host = new ComputeProfilePersistenceTestHost(Fixture);
        var update = host.GetRequiredService<PersistUpdatedComputeProfile>();
        var current = ComputeProfileTestData.CreateProfile(ObjectId.GenerateNewId().ToString());

        await Assert.ThrowsAsync<InvalidOperationException>(() => update(
            current,
            current with { Architecture = ComputeArchitecture.Arm64, Revision = 2 },
            TestAuditActors.User));
    }

    [Fact]
    public async Task Create_aborts_without_persisting_the_profile_when_target_reference_change_is_rejected()
    {
        await PrepareDatabaseAsync();
        var target = ComputeProfileTestData.CreateTarget();
        await Fixture.DbContext.DeploymentTargets.InsertOneAsync(target);
        ApplyDeploymentTargetReferenceChanges rejectReferences = (
            request, session,
            cancellationToken) => Task.FromResult(
            new ApplyDeploymentTargetReferenceChangesOutcome(
                new DeploymentTargetReferenceChangeRejected(
                    request.Owner,
                    request.AddedDeploymentTargetIds.Concat(request.RemovedDeploymentTargetIds).ToArray())));
        using var host = new ComputeProfilePersistenceTestHost(Fixture, rejectReferences);
        var profile = ComputeProfileTestData.CreateProfile(target.Id);

        var result = await host.GetRequiredService<PersistCreatedComputeProfile>()(profile, TestAuditActors.User);

        Assert.IsType<DeploymentTargetReferenceChangeRejected>(result.Value);
        Assert.Equal(
            0,
            await Fixture.Database
                .GetCollection<ComputeProfile>("ComputeProfiles")
                .CountDocumentsAsync(ComputeProfileById(profile.Id)));
        Assert.Equal(
            0,
            await Fixture.DbContext.DeploymentTargetReferences.CountDocumentsAsync(
                ComputeProfileReferences(profile.Id)));
    }

    [Fact]
    public async Task Delete_rejects_default_and_unregisters_nondefault_target_references()
    {
        await PrepareDatabaseAsync();
        var target = ComputeProfileTestData.CreateTarget();
        await Fixture.DbContext.DeploymentTargets.InsertOneAsync(target);
        using var host = new ComputeProfilePersistenceTestHost(Fixture);
        var create = host.GetRequiredService<PersistCreatedComputeProfile>();
        var update = host.GetRequiredService<PersistUpdatedComputeProfile>();
        var delete = host.GetRequiredService<DeleteComputeProfile>();
        var defaultProfileOutcome = await create(
            ComputeProfileTestData.CreateProfile(target.Id, isDefault: true, displayName: "Default"),
            TestAuditActors.User);
        var defaultProfile = Assert.IsType<ComputeProfile>(defaultProfileOutcome.Value);
        var otherOutcome = await create(
            ComputeProfileTestData.CreateProfile(target.Id, displayName: "Other"),
            TestAuditActors.User);
        var other = Assert.IsType<ComputeProfile>(otherOutcome.Value);

        var demotion = defaultProfile.Reconfigure(
            defaultProfile.DisplayName,
            defaultProfile.Description,
            defaultProfile.AllowedResourceTypes.Select(ResourceTypeId.Create),
            defaultProfile.TenantAccess,
            defaultProfile.TargetMappings,
            defaultProfile.IsEnabled,
            isDefault: false,
            defaultProfile.UpdatedAtUtc.AddMinutes(1));
        Assert.IsType<DefaultComputeProfileCannotBeDemoted>(
            (await update(defaultProfile, demotion, TestAuditActors.User)).Value);

        var defaultDelete = await delete(defaultProfile.Id, defaultProfile.Revision, TestAuditActors.User);
        Assert.IsType<DefaultComputeProfileCannotBeDeleted>(defaultDelete.Value);
        Assert.IsType<ComputeProfileDeleted>((await delete(other.Id, other.Revision, TestAuditActors.User)).Value);

        Assert.Equal(
            0,
            await Fixture.Database
                .GetCollection<ComputeProfile>("ComputeProfiles")
                .CountDocumentsAsync(ComputeProfileById(other.Id)));
        Assert.Equal(
            0,
            await Fixture.DbContext.DeploymentTargetReferences.CountDocumentsAsync(ComputeProfileReferences(other.Id)));
        Assert.Equal(
            1,
            await Fixture.DbContext.DeploymentTargetReferences.CountDocumentsAsync(
                ComputeProfileReferences(defaultProfile.Id)));
    }

    [Fact]
    public async Task Delete_rejects_a_profile_referenced_by_resource_deployment_snapshot()
    {
        await PrepareDatabaseAsync();
        var target = ComputeProfileTestData.CreateTarget();
        await Fixture.DbContext.DeploymentTargets.InsertOneAsync(target);
        using var host = new ComputeProfilePersistenceTestHost(Fixture);
        var profileOutcome = await host.GetRequiredService<PersistCreatedComputeProfile>()(
            ComputeProfileTestData.CreateProfile(target.Id), TestAuditActors.User);
        var profile = Assert.IsType<ComputeProfile>(profileOutcome.Value);
        await Fixture.Database
            .GetCollection<BsonDocument>("ResourceDeployments")
            .InsertOneAsync(
                new BsonDocument
                {
                    ["ResolvedPlacement"] = new BsonDocument
                    {
                        ["Compute"] = new BsonDocument
                        {
                            ["ComputeProfileId"] = ObjectId.Parse(profile.Id),
                        },
                    },
                });

        var result = await host.GetRequiredService<DeleteComputeProfile>()(
            profile.Id,
            profile.Revision,
            TestAuditActors.User);

        Assert.IsType<ComputeProfileReferencedByResourceDeployment>(result.Value);
        Assert.Equal(
            1,
            await Fixture.Database
                .GetCollection<ComputeProfile>("ComputeProfiles")
                .CountDocumentsAsync(ComputeProfileById(profile.Id)));
        Assert.Equal(
            1,
            await Fixture.DbContext.DeploymentTargetReferences.CountDocumentsAsync(
                ComputeProfileReferences(profile.Id)));
    }

    [Fact]
    public async Task Delete_rejects_stale_revision_and_keeps_target_reference()
    {
        await PrepareDatabaseAsync();
        var target = ComputeProfileTestData.CreateTarget();
        await Fixture.DbContext.DeploymentTargets.InsertOneAsync(target);
        using var host = new ComputeProfilePersistenceTestHost(Fixture);
        var profileOutcome = await host.GetRequiredService<PersistCreatedComputeProfile>()(
            ComputeProfileTestData.CreateProfile(target.Id), TestAuditActors.User);
        var profile = Assert.IsType<ComputeProfile>(profileOutcome.Value);

        var result = await host.GetRequiredService<DeleteComputeProfile>()(
            profile.Id,
            profile.Revision + 1,
            TestAuditActors.User);

        Assert.IsType<ComputeProfileRevisionConflict>(result.Value);
        Assert.Equal(
            1,
            await Fixture.Database
                .GetCollection<ComputeProfile>("ComputeProfiles")
                .CountDocumentsAsync(ComputeProfileById(profile.Id)));
        Assert.Equal(
            1,
            await Fixture.DbContext.DeploymentTargetReferences.CountDocumentsAsync(
                ComputeProfileReferences(profile.Id)));
    }

    [Fact]
    public async Task Default_promotion_batches_legacy_defaults_and_keeps_both_history_snapshots()
    {
        await PrepareDatabaseAsync();
        // This Fixture-only legacy catalog deliberately predates the unique-default index.
        var profiles = Fixture.Database.GetCollection<ComputeProfile>("ComputeProfiles");
        await profiles.Indexes.DropOneAsync("UX_ComputeProfiles_Default");
        var target = ComputeProfileTestData.CreateTarget();
        await Fixture.DbContext.DeploymentTargets.InsertOneAsync(target);
        var legacy = Enumerable.Range(0, 129)
            .Select(index => ComputeProfileTestData.CreateProfile(
                target.Id,
                isDefault: true,
                displayName: $"Legacy {index}"))
            .ToArray();
        await profiles.InsertManyAsync(legacy);

        var commands = new ConcurrentQueue<(string Collection, int Count)>();
        var settings = Fixture.Client.Settings.Clone();
        settings.ClusterConfigurator = cluster => cluster.Subscribe<CommandStartedEvent>(started =>
        {
            if (started.CommandName == "update")
                commands.Enqueue((started.Command["update"].AsString, started.Command["updates"].AsBsonArray.Count));
        });
        var client = new MongoClient(settings);
        using var host = new ComputeProfilePersistenceTestHost(
            Fixture,
            database: client.GetDatabase(Fixture.Database.DatabaseNamespace.DatabaseName));
        var promoted = ComputeProfileTestData.CreateProfile(target.Id, isDefault: true);
        Assert.IsType<ComputeProfile>(
            (await host.GetRequiredService<PersistCreatedComputeProfile>()(promoted, TestAuditActors.User)).Value);

        var demotions = commands.Where(command => command.Collection == "ComputeProfiles").ToArray();
        Assert.Equal(2, demotions.Length);
        Assert.All(demotions, command => Assert.InRange(command.Count, 1, 128));
        var historyCommands = commands.Where(command => command.Collection == "ComputeProfileRevisions").ToArray();
        Assert.Equal(3, historyCommands.Length); // Two demotion batches plus the new profile.
        Assert.All(historyCommands, command => Assert.InRange(command.Count, 1, 256));
        var history = await Fixture.Database
            .GetCollection<ComputeProfileRevision>("ComputeProfileRevisions")
            .Find(Builders<ComputeProfileRevision>.Filter.Empty)
            .ToListAsync();
        Assert.Equal(259, history.Count);
        foreach (var original in legacy)
        {
            Assert.True(
                Assert.Single(history, item => item.ComputeProfileId == original.Id && item.Revision == 1)
                    .Snapshot.IsDefault);
            Assert.False(
                Assert.Single(history, item => item.ComputeProfileId == original.Id && item.Revision == 2)
                    .Snapshot.IsDefault);
        }

        Assert.Equal(
            promoted.Id,
            (await profiles.Find(Builders<ComputeProfile>.Filter.Eq(item => item.IsDefault, true)).SingleAsync()).Id);
    }

    [Fact]
    public async Task Default_promotion_rolls_back_demotions_and_history_if_outbox_fails()
    {
        await PrepareDatabaseAsync();
        var target = ComputeProfileTestData.CreateTarget();
        await Fixture.DbContext.DeploymentTargets.InsertOneAsync(target);
        var old = ComputeProfileTestData.CreateProfile(target.Id, isDefault: true);
        await Fixture.Database.GetCollection<ComputeProfile>("ComputeProfiles").InsertOneAsync(old);
        using var host = new ComputeProfilePersistenceTestHost(
            Fixture,
            storeOutboxWrites: (
                _, _,
                _) => throw new InvalidOperationException("Injected outbox failure"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host.GetRequiredService<PersistCreatedComputeProfile>()(
                ComputeProfileTestData.CreateProfile(target.Id, isDefault: true), TestAuditActors.User));
        var remaining = await Fixture.Database
            .GetCollection<ComputeProfile>("ComputeProfiles")
            .Find(AllComputeProfiles())
            .SingleAsync();
        Assert.Equal(old.Id, remaining.Id);
        Assert.Equal(old.Revision, remaining.Revision);
        Assert.True(remaining.IsDefault);
        Assert.Equal(
            0,
            await Fixture.Database
                .GetCollection<ComputeProfileRevision>("ComputeProfileRevisions")
                .CountDocumentsAsync(Builders<ComputeProfileRevision>.Filter.Empty));
    }

    private async Task PrepareDatabaseAsync()
    {
        await new DeploymentTargetReferenceMigration().Up(Fixture.Database);
        await new ComputeProfileSchemaValidationMigration().Up(Fixture.Database);
        await new ComputeProfileIndexesMigration().Up(Fixture.Database);
        await new ResourceDeploymentComputeProfileIndexMigration().Up(Fixture.Database);
    }

    private static ComputeProfile Reconfigure(
        ComputeProfile current,
        string description,
        params string[] targetIds) => current.Reconfigure(
        current.DisplayName,
        description,
        current.AllowedResourceTypes.Select(ResourceTypeId.Create),
        current.TenantAccess,
        targetIds.Select(ComputeProfileTestData.CreateMapping),
        current.IsEnabled,
        current.IsDefault,
        current.UpdatedAtUtc.AddMinutes(1));

    private IMongoCollection<BsonDocument> Deployments =>
        Fixture.Database.GetCollection<BsonDocument>("ResourceDeployments");

    private static BsonDocument Placement(string computeProfileId, string targetId) => new()
    {
        ["ResolvedPlacement"] = new BsonDocument
        {
            ["DeploymentTargetId"] = ObjectId.Parse(targetId),
            ["Compute"] = new BsonDocument { ["ComputeProfileId"] = ObjectId.Parse(computeProfileId) },
        },
    };

    private Task<long> CountReferencesAsync(string computeProfileId) =>
        Fixture.DbContext.DeploymentTargetReferences.CountDocumentsAsync(ComputeProfileReferences(computeProfileId));

    private static FilterDefinition<ComputeProfile> AllComputeProfiles() => Builders<ComputeProfile>.Filter.Empty;

    private static FilterDefinition<ComputeProfile> ComputeProfileById(string computeProfileId) =>
        Builders<ComputeProfile>.Filter.Eq(profile => profile.Id, computeProfileId);

    private static FilterDefinition<DeploymentTargetReference> ComputeProfileReferences(string? computeProfileId = null)
    {
        var filter = Builders<DeploymentTargetReference>.Filter.Eq(reference => reference.OwnerType, "compute-profile");
        return computeProfileId is null
            ? filter
            : Builders<DeploymentTargetReference>.Filter.And(
                filter,
                Builders<DeploymentTargetReference>.Filter.Eq(reference => reference.OwnerId, computeProfileId));
    }
}
