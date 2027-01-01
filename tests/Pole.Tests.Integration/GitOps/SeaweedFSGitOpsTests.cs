// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Audit.Domain;
using Pole.Features.GitOps.Application.Jobs;
using Pole.Features.GitOps.Application.Lifecycle;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Postgres.Domain;
using Pole.Features.Quotas.Contracts;
using Pole.Features.Quotas.Domain;
using Pole.Features.Quotas.Primitives;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.SeaweedFS.Application.Commands;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Declarations;
using Pole.Features.SeaweedFS.Application.Endpoints.Services;
using Pole.Features.SeaweedFS.Application.Lifecycle;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.Secrets.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

[Collection(IntegrationTestCollection.Tenant3)]
public sealed class SeaweedFSGitOpsTests(
    MongoReplicaSetFixture fixture
) : DeclarativePipelineTestBase(fixture)
{
    [Fact]
    public async Task Declared_instance_is_prepared_activated_repaired_and_protected_from_manual_changes()
    {
        await Fixture.PrepareNamedCatalogAsync();
        var files = SeaweedFSSnapshot();

        var created = await Apply(files);

        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, created.Status);
        var instance = await LoadSeaweedFSAsync();
        Assert.IsType<ActiveSeaweedFSLifecycle>(instance.Lifecycle);
        Assert.Equal(SeaweedFSMode.SingleNode, instance.Spec.Mode);
        Assert.IsType<EmbeddedSeaweedFSMetadata>(instance.Spec.Metadata);
        Assert.True(instance.Tags.SetEquals(["media", "production"]));
        var placement = await DbContext.ResourceDeployments.Find(item => item.ResourceId == instance.Id).SingleAsync();
        Assert.IsNotType<PreparedResourceDeploymentState>(placement.State);
        Assert.Equal(
            "seaweedfs-storage",
            (await DbContext.StorageProfiles
                .Find(item => item.Id == placement.ResolvedPlacement.Storage!.StorageProfileId)
                .SingleAsync()).TechnicalName);
        Assert.True(
            await Fixture.Database
                .GetCollection<Secret>("Secrets")
                .Find(item => item.TenantId == Data.TenantId && item.Id == instance.AdminSecretId)
                .AnyAsync());

        await SeaweedFSInstances.ReplaceOneAsync(
            item => item.Id == instance.Id,
            instance with { Revision = instance.Revision + 1, Tags = ImmutableHashSet.Create("drift-private-value") });
        var repairedRun = await Apply(files);
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, repairedRun.Status);
        var repaired = await SeaweedFSInstances.Find(item => item.Id == instance.Id).SingleAsync();
        Assert.True(repaired.Tags.SetEquals(instance.Tags));
        var operations = (await Services.GetRequiredService<GitRepositoryQueries>()
            .OperationsAsync(Data.TenantId, source, repairedRun.Context!.RunId, 1, 20, default))!.Items;
        var configure = operations.Single(item => item.Kind == SeaweedFSResourceDeployment.GitOpsKind &&
                item.Phase == DeclarationPhase.Configure)
            .Plan!;
        Assert.Equal(GitPlannedAction.Update, configure.Action);
        Assert.Contains("configuration.tags", configure.ChangedFields);
        Assert.DoesNotContain("drift-private-value", JsonSerializer.Serialize(operations));

        var events = await BusinessEvents();
        var stableRun = await Apply(files);
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, stableRun.Status);
        Assert.Equal(
            repaired.Revision,
            (await SeaweedFSInstances.Find(item => item.Id == instance.Id).SingleAsync()).Revision);
        Assert.Equal(events, await BusinessEvents());

        var detail = await ActivatorUtilities.CreateInstance<GetSeaweedFSServiceHandler>(Services)
            .HandleAsync(new GetSeaweedFSServiceRequest(instance.Id, instance.TenantId));
        Assert.NotNull(Assert.IsType<SeaweedFSServiceDto>(detail.Value).GitOps);
        Assert.IsType<SeaweedFSGitOwnedConfiguration>(
            Assert.IsType<SeaweedFSCommandError>((await DeleteSeaweedFSAsync(instance.Name)).Value).Value);
        Assert.Equal(events, await BusinessEvents());

        // Creation and the drift repair are recorded for their runs; the stable run and the rejected manual
        // changes record nothing.
        var records = await Fixture.Database.AuditRecordsForAsync(Data.TenantId, instance.Id);
        Assert.Equal(["pole/seaweedfs.created", "pole/seaweedfs.updated"], records.Select(record => record.ActionId));
        Assert.Equal(
            [
                new AutomationAuditActorRecord("pole/gitops-source", source, created.Context!.RunId, null),
                new AutomationAuditActorRecord("pole/gitops-source", source, repairedRun.Context!.RunId, null),
            ],
            records.Select(record => record.Actor));
        Assert.Equal([new AuditChangeRecord("tags", null)], records[1].Changes);
        Assert.DoesNotContain("drift-private-value", records.ToJson(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Single_node_instance_rejects_existing_metadata_before_any_write()
    {
        await Fixture.PrepareNamedCatalogAsync();

        var result = await Apply(SeaweedFSSnapshot(metadata: "shared-database"));

        Assert.NotEqual(RepositoryPipelineStatus.ConfigurationApplied, result.Status);
        Assert.False(await SeaweedFSInstances.Find(item => item.TenantId == Data.TenantId).AnyAsync());
    }

    [Fact]
    public async Task Confirmed_removal_starts_retained_deletion_instead_of_purging()
    {
        await Fixture.PrepareNamedCatalogAsync();
        var files = SeaweedFSSnapshot();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        var instance = await LoadSeaweedFSAsync();
        var sources = Services.GetRequiredService<GitRepositorySources>();
        var owner = (await sources.LoadAsync(Data.TenantId, source, default))!;
        repository.Publish(
            owner.Repository.ExternalRepositoryId,
            [AdoptionManifest("ResourceGroup", files)],
            "remove-seaweedfs");

        var previews = Services.GetRequiredService<GitLifecyclePreviews>();
        var preview = Assert.IsType<GitOperationPreview>(
            (await previews.CreateAsync(
                new CreateLifecyclePreview(
                    new GitSourceIdentity(owner.TenantId, owner.Id),
                    owner.Revision,
                    new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Remove)),
                default)).Value);
        Assert.IsType<GitLifecycleScheduled>(
            (await previews.ConfirmAsync(
                new ConfirmLifecyclePreview(
                    new GitSourceIdentity(owner.TenantId, owner.Id),
                    preview.Id,
                    preview.Revision,
                    Data.UserId),
                TestAuditActors.User,
                default)).Value);
        await Services.GetRequiredService<RepositorySourceJob>()
            .ProcessAsync(new GitSourceIdentity(owner.TenantId, owner.Id), default);

        var removed = await SeaweedFSInstances.Find(item => item.Id == instance.Id).SingleAsync();
        var deleting = Assert.IsType<DeletingSeaweedFSLifecycle>(removed.Lifecycle);
        Assert.True(deleting.DeletionDeadlineUtc > deleting.RequestedAtUtc);
        Assert.True(removed.ReservesName);
        var deletion = Assert.Single(
            await Fixture.Database.AuditRecordsForAsync(Data.TenantId, instance.Id),
            record => record.ActionId == "pole/seaweedfs.deletion-requested");
        var actor = Assert.IsType<AutomationAuditActorRecord>(deletion.Actor);
        Assert.Equal(("pole/gitops-source", source), (actor.SourceType, actor.SourceId));
        Assert.NotNull(actor.RunId);
    }

    [Fact]
    public async Task A_new_commit_is_applied_during_the_retention_and_the_purged_instance_leaves_the_inventory()
    {
        await Fixture.PrepareNamedCatalogAsync();
        var files = SeaweedFSSnapshot();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        var instance = await LoadSeaweedFSAsync();
        var group = AdoptionManifest("ResourceGroup", files);
        var waiting = await ConfirmRemovalAsync([group], "remove-seaweedfs");
        Assert.IsType<GitRunWaitingCleanup>(waiting.State);
        var deleting = await SeaweedFSInstances.Find(item => item.Id == instance.Id).SingleAsync();

        await MakeCheckDueAsync(waiting);
        // The first pass ends the waiting run, and the second one takes the new commit.
        await Apply([group], commit: "next");
        var next = await Pipeline.RecoverAsync(new GitSourceIdentity(Data.TenantId, source));

        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, next.Status);
        var retained = await SeaweedFSInstances.Find(item => item.Id == instance.Id).SingleAsync();
        Assert.Equal((deleting.Revision, deleting.Lifecycle), (retained.Revision, retained.Lifecycle));
        Assert.Contains(await OwnedKindsAsync(), kind => kind == SeaweedFSResourceDeployment.GitOpsKind);

        await SeaweedFSInstances.ReplaceOneAsync(
            item => item.Id == instance.Id,
            deleting with { Lifecycle = new DeletedSeaweedFSLifecycle(DateTime.UtcNow), ReservesName = false });
        Assert.Equal(
            RepositoryPipelineStatus.ConfigurationApplied,
            (await Apply([group], commit: "after-purge")).Status);
        Assert.DoesNotContain(await OwnedKindsAsync(), kind => kind == SeaweedFSResourceDeployment.GitOpsKind);
    }

    [Fact]
    public async Task A_returned_declaration_waits_for_the_purge_and_a_user_can_save_the_data_by_detach_and_restore()
    {
        await Fixture.PrepareNamedCatalogAsync();
        var files = SeaweedFSSnapshot();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        var instance = await LoadSeaweedFSAsync();
        var waiting = await ConfirmRemovalAsync([AdoptionManifest("ResourceGroup", files)], "remove-seaweedfs");
        await MakeCheckDueAsync(waiting);
        await Apply(files, commit: "returned");

        await Pipeline.RecoverAsync(new GitSourceIdentity(Data.TenantId, source));

        var blocked = await Pipeline.LatestAsync(source);
        Assert.Equal(GitRunCompletion.Blocked, Assert.IsType<GitRunFinished>(blocked.State).Completion);
        Assert.Equal(nameof(SeaweedFSDeclarationError.ResourceDeleting), Assert.Single(blocked.Diagnostics).Code);
        Assert.IsType<SeaweedFSGitOwnedConfiguration>(
            Assert.IsType<SeaweedFSCommandError>((await RestoreSeaweedFSAsync(instance.Name)).Value).Value);

        await RetainAsManualAsync();
        Assert.IsType<SeaweedFSSaved>((await RestoreSeaweedFSAsync(instance.Name)).Value);

        var restored = await SeaweedFSInstances.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        Assert.Equal(instance.Id, restored.Id);
        Assert.IsType<ActiveSeaweedFSLifecycle>(restored.Lifecycle);
    }

    private Task MakeCheckDueAsync(GitReconciliationRun waiting) => Fixture.Database
        .GetCollection<GitReconciliationRun>("GitReconciliationRuns")
        .UpdateOneAsync(
            item => item.Id == waiting.Id,
            Builders<GitReconciliationRun>.Update.Set(
                item => item.State,
                new GitRunWaitingCleanup(1, DateTime.UtcNow.AddMinutes(-1))));

    private Task<List<string>> OwnedKindsAsync() => Inventory
        .Find(item => item.TenantId == Data.TenantId && item.SourceId == source)
        .Project(item => item.Kind)
        .ToListAsync();

    [Fact]
    public async Task Replicated_instance_claims_its_existing_metadata_database_on_activation_once()
    {
        await Fixture.PrepareNamedCatalogAsync();
        var cluster = await SeedMetadataClusterAsync("shared-ha");
        var files = SeaweedFSSnapshot(metadata: "shared-ha", mode: "Replicated");

        var created = await Apply(files);

        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, created.Status);
        var instance = await LoadSeaweedFSAsync();
        Assert.IsType<ActiveSeaweedFSLifecycle>(instance.Lifecycle);
        Assert.Equal(cluster.Id, Assert.IsType<ExistingPostgresSeaweedFSMetadata>(instance.Spec.Metadata).PostgresId);
        var claims = Services.GetRequiredService<IMongoCollection<PostgresManagedDatabase>>();
        var claim = Assert.Single(await claims.Find(item => item.TenantId == Data.TenantId).ToListAsync());
        Assert.Equal(instance.Id, claim.Owner.ResourceId);
        Assert.Equal(cluster.Id, claim.ClusterId);

        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        Assert.Single(await claims.Find(item => item.TenantId == Data.TenantId).ToListAsync());
    }

    [Theory]
    [InlineData(true, GitLifecycleBlockerManager.ThisSourceDeclared)]
    [InlineData(false, GitLifecycleBlockerManager.ThisSourceRemoved)]
    public async Task A_cluster_with_a_metadata_database_names_the_instance_that_blocks_its_removal(
        bool declared,
        GitLifecycleBlockerManager managedBy)
    {
        await Fixture.PrepareNamedCatalogAsync();
        var cluster = await SeedMetadataClusterAsync("shared-ha");
        var files = SeaweedFSSnapshot("shared-ha", "Replicated");
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        var instance = await LoadSeaweedFSAsync();
        await Inventory.InsertOneAsync(
            await Inventory.Find(item => item.ResourceId == instance.Id).SingleAsync() with
            {
                Id = $"{Data.TenantId}/PostgresCluster/{cluster.Name}",
                Kind = "PostgresCluster",
                Name = cluster.Name,
                ResourceId = cluster.Id,
            });
        var owner = (await Services.GetRequiredService<GitRepositorySources>()
            .LoadAsync(Data.TenantId, source, default))!;
        repository.Publish(
            owner.Repository.ExternalRepositoryId,
            declared ? files : [AdoptionManifest("ResourceGroup", files)],
            "remove");

        var outcome = await Services.GetRequiredService<GitLifecyclePreviews>()
            .CreateAsync(
                new CreateLifecyclePreview(
                    new GitSourceIdentity(owner.TenantId, owner.Id),
                    owner.Revision,
                    new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Remove)),
                default);

        var rejected = Assert.IsType<GitPreviewRejected>(outcome.Value);
        Assert.Equal(cluster.Id, rejected.Resource!.ResourceId);
        var blockers = Assert.IsType<GitLifecycleDependencyRetained>(rejected.Failure).Blockers!;
        var blocker = Assert.Single(blockers.Items);
        Assert.Equal(Reference("SeaweedFSService", instance.Id).ResourceId, blocker.Dependent.ResourceId);
        Assert.Equal(managedBy, blocker.ManagedBy);
    }

    [Fact]
    public async Task A_metadata_cluster_group_and_scope_report_and_fence_their_dependent_instance()
    {
        await Fixture.PrepareNamedCatalogAsync();
        var cluster = await SeedMetadataClusterAsync("shared-ha");
        var applied = await Apply(SeaweedFSSnapshot("shared-ha", "Replicated"));
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, applied.Status);
        var instance = await LoadSeaweedFSAsync();
        var placement = await DbContext.ResourceDeployments.Find(item => item.ResourceId == instance.Id).SingleAsync();
        var provider = Services.GetServices<IDeclarativeLifecycleDependencyProvider>()
            .Single(item => item.DependencyOwner == "SeaweedFS");
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();

        Task<IReadOnlyList<GitLifecycleDependency>> Read(
            string kind,
            string id,
            string? tenantId = null) => provider.ReadDependenciesAsync(
            new ReadLifecycleDependenciesRequest(tenantId ?? Data.TenantId, Reference(kind, id)),
            session,
            default);

        foreach (var (kind, id) in new[]
                 {
                     ("PostgresCluster", cluster.Id), ("ResourceGroup", instance.ResourceGroupId),
                     ("IsolationScope", placement.IsolationScopeId)
                 })
        {
            var dependency = Assert.Single(await Read(kind, id));
            Assert.Equal(instance.Id, dependency.Dependent.ResourceId);
            Assert.Equal(Reference(kind, id), dependency.Target);
            Assert.Empty(await Read(kind, Id()));
            Assert.Empty(await Read(kind, id, Id()));
        }

        Assert.Empty(await Read("RedisService", cluster.Id));

        var reviewed = await Read("PostgresCluster", cluster.Id);
        var fence = new FenceLifecycleDependenciesRequest(
            Data.TenantId,
            Reference("PostgresCluster", cluster.Id),
            reviewed);
        Assert.IsType<DeclarationFenced>((await provider.FenceDependenciesAsync(fence, session, default)).Value);
        // The fence changed the reviewed version, so the same review cannot be used twice.
        Assert.IsType<DeclarationPreconditionsChanged>(
            (await provider.FenceDependenciesAsync(fence, session, default)).Value);
        Assert.IsType<DeclarationPreconditionsChanged>(
            (await provider.FenceDependenciesAsync(fence with { Expected = [] }, session, default)).Value);
        await session.AbortTransactionAsync();
    }

    [Fact]
    public async Task A_manual_instance_is_adopted_without_changing_it()
    {
        await Fixture.PrepareNamedCatalogAsync();
        var files = SeaweedFSSnapshot();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        await RetainAsManualAsync();
        var original = await LoadSeaweedFSAsync();
        var placement = await DbContext.ResourceDeployments.Find(item => item.ResourceId == original.Id).SingleAsync();
        using var host = AdoptionHost();
        using var scope = host.CreateScope();
        var adopter = await AdoptionSourceAsync([AdoptionManifest("SeaweedFSService", files)]);

        var previews = scope.ServiceProvider.GetRequiredService<GitLifecyclePreviews>();
        var preview = Assert.IsType<GitOperationPreview>(
            (await PreviewAdoptionAsync(previews, adopter, original)).Value);
        Assert.Contains(preview.References, item => item.Target.ResourceId == original.ResourceGroupId);
        var scheduled = Assert.IsType<GitLifecycleScheduled>(
            (await previews.ConfirmAsync(
                new ConfirmLifecyclePreview(
                    new GitSourceIdentity(adopter.TenantId, adopter.Id),
                    preview.Id,
                    preview.Revision,
                    Data.UserId),
                TestAuditActors.User,
                default)).Value);
        await scope.ServiceProvider
            .GetRequiredService<RepositorySourceJob>()
            .ProcessAsync(new GitSourceIdentity(adopter.TenantId, adopter.Id), default);

        var run = (await scope.ServiceProvider
            .GetRequiredService<GitRepositorySources>()
            .RunAsync(adopter.TenantId, adopter.Id, scheduled.RunId, default))!;
        Assert.True(
            run.State is GitRunFinished { Completion: GitRunCompletion.ConfigurationApplied },
            string.Join(",", run.Diagnostics.Select(item => item.Code)));
        Assert.Equal(original.Id, (await Inventory.Find(item => item.SourceId == adopter.Id).SingleAsync()).ResourceId);
        var adopted = await LoadSeaweedFSAsync();
        Assert.Equal(
            (original.Revision, original.Spec, original.AdminSecretId),
            (adopted.Revision, adopted.Spec, adopted.AdminSecretId));
        Assert.Equal(
            placement.DesiredGeneration,
            (await DbContext.ResourceDeployments.Find(item => item.Id == placement.Id).SingleAsync())
            .DesiredGeneration);
    }

    [Fact]
    public async Task Adoption_is_rejected_when_an_immutable_field_differs()
    {
        await Fixture.PrepareNamedCatalogAsync();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(SeaweedFSSnapshot())).Status);
        await RetainAsManualAsync();
        var original = await LoadSeaweedFSAsync();
        using var host = AdoptionHost();
        using var scope = host.CreateScope();
        var adopter = await AdoptionSourceAsync([AdoptionManifest("SeaweedFSService", SeaweedFSSnapshot(sizeGb: 20))]);

        var outcome = await PreviewAdoptionAsync(
            scope.ServiceProvider.GetRequiredService<GitLifecyclePreviews>(),
            adopter,
            original);

        Assert.IsType<GitPreviewRejected>(outcome.Value);
        Assert.Equal(0, await Inventory.CountDocumentsAsync(item => item.SourceId == adopter.Id));
    }

    private static GitLifecycleResourceReference Reference(string kind, string id) =>
        new(new ResourceAddress(kind, "reviewed"), id);

    private ServiceProvider AdoptionHost() => TestServiceProviderFactory.Create(
        Fixture,
        services =>
        {
            ConfigureServices(services);
            NamedCatalogTestData.ConfigureIsolatedApi(services);
        });

    private static Task<CreateLifecyclePreviewOutcome> PreviewAdoptionAsync(
        GitLifecyclePreviews previews,
        RepositorySource adopter,
        SeaweedFSService instance) => previews.CreateAsync(
        new CreateLifecyclePreview(
            new GitSourceIdentity(adopter.TenantId, adopter.Id),
            adopter.Revision,
            new GitPreviewAdoption([new GitResourceIdentity("SeaweedFSService", instance.Name, instance.Id)])),
        default);
}

/// <summary>The retention job scans every tenant, so this case owns its database.</summary>
[Collection(IntegrationTestCollection.Global4)]
public sealed class SeaweedFSPreparedPurgeTests(
    MongoReplicaSetFixture fixture
) : IsolatedDeclarativePipelineTestBase(fixture)
{
    [Fact]
    public async Task A_never_activated_instance_is_purged_without_activating_its_deferred_placement()
    {
        await Fixture.PrepareNamedCatalogAsync();
        // Prepare succeeds, but an asynchronous metadata cluster blocks Configure.
        await SeedMetadataClusterAsync("asynchronous", PostgresReplicationMode.Asynchronous);
        Assert.Equal(
            RepositoryPipelineStatus.Blocked,
            (await Apply(SeaweedFSSnapshot("asynchronous", "Replicated"))).Status);
        var instance = await LoadSeaweedFSAsync();
        Assert.IsType<PreparedSeaweedFSLifecycle>(instance.Lifecycle);
        Assert.IsType<PreparedResourceDeploymentState>((await LoadPlacementAsync(instance)).State);
        Assert.NotEqual(0, await CpuUsageAsync());
        await RetainAsManualAsync();

        Assert.IsType<SeaweedFSSaved>((await DeleteSeaweedFSAsync(instance.Name)).Value);
        Assert.IsType<PreparedResourceDeploymentState>((await LoadPlacementAsync(instance)).State);
        // A prepared instance is retired without applying its placement, and the request is still recorded.
        var deletion = Assert.Single(
            await Fixture.Database.AuditRecordsForAsync(Data.TenantId, instance.Id),
            record => record.ActionId == "pole/seaweedfs.deletion-requested");
        Assert.Equal(new UserAuditActorRecord(TestAuditActors.UserId, null), deletion.Actor);

        await PurgeAsync();
        Assert.IsType<PurgingSeaweedFSLifecycle>((await LoadSeaweedFSAsync()).Lifecycle);
        var deleting = await LoadPlacementAsync(instance);
        Assert.Equal(ResourceDeploymentOperation.Delete, deleting.DesiredOperation);
        Assert.NotEqual(0, await CpuUsageAsync());

        await ConfirmPlacementDeletionAsync(instance);
        await PurgeAsync();

        var purged = await LoadSeaweedFSAsync();
        Assert.IsType<DeletedSeaweedFSLifecycle>(purged.Lifecycle);
        Assert.False(purged.ReservesName);
        Assert.Equal(
            new SystemAuditActorRecord("pole/seaweedfs-retention"),
            Assert.Single(
                    await Fixture.Database.AuditRecordsForAsync(Data.TenantId, instance.Id),
                    record => record.ActionId == "pole/seaweedfs.purged")
                .Actor);
        Assert.Equal(0, await CpuUsageAsync());
        Assert.Equal(
            0,
            await DbContext.ResourceRegistrations.CountDocumentsAsync(item => item.ResourceId == instance.Id));
        Assert.Equal(
            0,
            await Services.GetRequiredService<IMongoCollection<PostgresManagedDatabase>>()
                .CountDocumentsAsync(item => item.TenantId == Data.TenantId));
    }

    /// <summary>
    ///     The run that removed the instance waits until the data is gone. It must end in the same way whether the time to
    ///     restore passed or a user ended it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_waiting_removal_finishes_after_the_deadline_and_after_an_erasure(bool erased)
    {
        await Fixture.PrepareNamedCatalogAsync();
        var files = SeaweedFSSnapshot();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        var waiting = await ConfirmRemovalAsync([AdoptionManifest("ResourceGroup", files)], "remove-seaweedfs");
        Assert.IsType<GitRunWaitingCleanup>(waiting.State);
        var instance = await LoadSeaweedFSAsync();
        var deleting = Assert.IsType<DeletingSeaweedFSLifecycle>(instance.Lifecycle);
        Assert.IsType<SeaweedFSGitOwnedConfiguration>(
            Assert.IsType<SeaweedFSCommandError>((await RestoreSeaweedFSAsync(instance.Name)).Value).Value);

        if (erased)
            Assert.IsType<SeaweedFSSaved>(
                (await SendAsUserAsync(new EraseSeaweedFS(Data.TenantId, instance.Name))).Value);
        else
            await SeaweedFSInstances.ReplaceOneAsync(
                item => item.Id == instance.Id,
                instance with { Lifecycle = deleting with { DeletionDeadlineUtc = DateTime.UtcNow } });

        // The run looks again before the purge and during it, and goes on waiting.
        await AssertStillWaitingAsync(waiting);
        await PurgeAsync();
        Assert.IsType<PurgingSeaweedFSLifecycle>((await LoadSeaweedFSAsync()).Lifecycle);
        await AssertStillWaitingAsync(waiting);
        await ConfirmPlacementDeletionAsync(instance);
        await PurgeAsync();
        Assert.IsType<DeletedSeaweedFSLifecycle>((await LoadSeaweedFSAsync()).Lifecycle);

        var finished = await ContinueAsync(waiting);

        Assert.True(
            finished.State is GitRunFinished { Completion: GitRunCompletion.ConfigurationApplied },
            $"{finished.State}: {string.Join(",", finished.Diagnostics.Select(item => item.Code))}");
        Assert.False(await Inventory.Find(item => item.ResourceId == instance.Id).AnyAsync());
    }

    /// <summary>A replacement creates the new instance only after the old one is erased, and "Erase now" ends the wait.</summary>
    [Fact]
    public async Task A_waiting_replacement_creates_the_new_instance_after_an_erasure()
    {
        await Fixture.PrepareNamedCatalogAsync();
        var files = SeaweedFSSnapshot();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        var old = await LoadSeaweedFSAsync();
        var waiting = await ConfirmLifecycleAsync(
            files,
            "replace-seaweedfs",
            new GitPreviewReplacement(
            [
                new GitReplacementSelection(
                    new GitResourceIdentity("SeaweedFSService", old.Name, old.Id),
                    "SeaweedFSService",
                    old.Name),
            ]));
        Assert.IsType<GitRunWaitingCleanup>(waiting.State);

        Assert.IsType<SeaweedFSSaved>((await SendAsUserAsync(new EraseSeaweedFS(Data.TenantId, old.Name))).Value);
        await PurgeAsync();
        await ConfirmPlacementDeletionAsync(old);
        await AssertStillWaitingAsync(waiting);
        Assert.Equal(1, await SeaweedFSInstances.CountDocumentsAsync(item => item.TenantId == Data.TenantId));
        await PurgeAsync();

        var finished = await ContinueAsync(waiting);

        Assert.True(
            finished.State is GitRunFinished { Completion: GitRunCompletion.ConfigurationApplied },
            $"{finished.State}: {string.Join(",", finished.Diagnostics.Select(item => item.Code))}");
        var created = await SeaweedFSInstances.Find(item => item.TenantId == Data.TenantId && item.Id != old.Id)
            .SingleAsync();
        Assert.Equal(old.Name, created.Name);
        Assert.IsType<ActiveSeaweedFSLifecycle>(created.Lifecycle);
    }

    /// <summary>The run accepts only the steps of the deletion that it started.</summary>
    [Fact]
    public async Task A_waiting_removal_is_stale_after_another_change_of_the_instance()
    {
        await Fixture.PrepareNamedCatalogAsync();
        var files = SeaweedFSSnapshot();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        var waiting = await ConfirmRemovalAsync([AdoptionManifest("ResourceGroup", files)], "remove-seaweedfs");
        var instance = await LoadSeaweedFSAsync();
        await SeaweedFSInstances.ReplaceOneAsync(
            item => item.Id == instance.Id,
            instance with { Revision = instance.Revision + 1 });

        var stopped = await ContinueAsync(waiting);

        Assert.True(stopped.State is GitRunFinished { Completion: GitRunCompletion.Blocked });
        Assert.Contains(stopped.Diagnostics, item => item.Code == "GitLifecycleApprovalStale");
    }

    /// <summary>The reconciler confirms that nothing exists on the target.</summary>
    private async Task ConfirmPlacementDeletionAsync(SeaweedFSService instance)
    {
        var deleting = await LoadPlacementAsync(instance);
        Assert.Equal(ResourceDeploymentOperation.Delete, deleting.DesiredOperation);
        await DbContext.ResourceDeployments.ReplaceOneAsync(
            item => item.Id == deleting.Id,
            deleting with
            {
                State = new DeletedResourceDeploymentState(deleting.DesiredGeneration, DateTime.UtcNow),
                ObservedGeneration = deleting.DesiredGeneration
            });
    }

    private Task PurgeAsync()
    {
        // The instance has no buckets, so native bucket cleanup must never run.
        PurgeSeaweedFSBucketData unexpected = (_, _) => Task.FromException<PurgeSeaweedFSBucketDataOutcome>(
            new InvalidOperationException("No bucket can be purged."));
        return ActivatorUtilities.CreateInstance<SeaweedFSRetentionJob>(Services, unexpected)
            .ProcessAsync(CancellationToken.None);
    }

    private Task<ResourceDeployment> LoadPlacementAsync(SeaweedFSService instance) => DbContext.ResourceDeployments
        .Find(item => item.ResourceId == instance.Id)
        .SingleAsync();

    private async Task<long> CpuUsageAsync()
    {
        var usage = await Services.GetRequiredService<IMongoCollection<TenantQuotaUsage>>()
            .Find(item => item.TenantId == Data.TenantId)
            .SingleAsync();
        return QuotaValues.GetValue(usage.Values, CpuQuota.QuotaKey);
    }
}
