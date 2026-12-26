// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.GitOps.Application.Endpoints.Sources;
using Pole.Features.GitOps.Application.Inventory;
using Pole.Features.GitOps.Application.Jobs;
using Pole.Features.GitOps.Application.Lifecycle;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Postgres.Application.ManagedDatabases;
using Pole.Features.Postgres.Contracts;
using Pole.Features.Postgres.Domain;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Domain;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.Postgres;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>
///     A PostgreSQL cluster that hosts the managed database of another resource must not be removed or replaced, and
///     must not block the plans that keep it.
/// </summary>
[Collection(IntegrationTestCollection.Tenant3)]
public sealed class ManagedDatabaseClusterLifecycleTests(
    MongoReplicaSetFixture fixture
) : DeclarativePipelineTestBase(fixture)
{
    private static readonly ManifestFile Spare = new(
        "spare.yaml",
        """
        apiVersion: gitops.vpole.cloud/v1alpha1
        kind: ResourceGroup
        metadata: {name: spare}
        spec: {}
        """);

    private IMongoCollection<PostgresManagedDatabase> Claims =>
        Services.GetRequiredService<IMongoCollection<PostgresManagedDatabase>>();

    private GitLifecyclePreviews Previews => Services.GetRequiredService<GitLifecyclePreviews>();

    [Fact]
    public async Task Plans_that_keep_the_cluster_are_accepted_and_leave_it_unchanged()
    {
        var instance = SeaweedFSSnapshot("database", "Replicated");
        var cluster = await DeclareAsync(instance);

        var withoutInstance = Assert.IsType<GitOperationPreview>(
            await PreviewAsync([.. Cluster(), AdoptionManifest("ResourceGroup", instance), Spare]));
        Assert.Equal(["SeaweedFSService/media"], Removed(withoutInstance));
        var detached = Assert.IsType<GitOperationPreview>(
            await PreviewAsync([.. Cluster(), .. instance, Spare], new GitPreviewDetachSource()));
        Assert.All(detached.Operations, item => Assert.Equal(GitLifecycleAction.Detach, item.Action));
        Assert.Contains(detached.Operations, item => item.Resource.ResourceId == cluster.Id);

        var run = await ConfirmRemovalAsync([.. Cluster(), .. instance], "without-spare");

        Assert.Equal(GitRunCompletion.ConfigurationApplied, Assert.IsType<GitRunFinished>(run.State).Completion);
        Assert.False(await Inventory.Find(item => item.SourceId == source && item.Name == "spare").AnyAsync());
        var current = await LoadClusterAsync(cluster.Id);
        Assert.Equal((cluster.Spec, cluster.Revision), (current.Spec, current.Revision));
        await AssertClusterKeptAsync(cluster);
    }

    [Fact]
    public async Task The_cluster_can_be_removed_after_its_instance_was_removed_and_purged()
    {
        var files = SeaweedFSSnapshot("database", "Replicated");
        var cluster = await DeclareAsync(files);
        ManifestFile[] remaining = [.. Cluster(), AdoptionManifest("ResourceGroup", files), Spare];

        var waiting = await ConfirmRemovalAsync(remaining, "without-instance");

        Assert.IsType<GitRunWaitingCleanup>(waiting.State);
        var instance = await LoadSeaweedFSAsync();
        Assert.IsType<DeletingSeaweedFSLifecycle>(instance.Lifecycle);
        await AssertClusterKeptAsync(cluster);
        await PurgeAsync(instance);
        await Fixture.Database
            .GetCollection<GitReconciliationRun>("GitReconciliationRuns")
            .UpdateOneAsync(
                item => item.Id == waiting.Id,
                Builders<GitReconciliationRun>.Update.Set(
                    item => item.State,
                    new GitRunWaitingCleanup(1, DateTime.UtcNow.AddMinutes(-1))));
        await ProcessAsync();
        // A synchronization of the same commit completes the removal, whatever the result of the waiting run (#437).
        Assert.Equal(
            RepositoryPipelineStatus.ConfigurationApplied,
            (await Apply(remaining, commit: "without-instance")).Status);
        Assert.False(await Inventory.Find(item => item.ResourceId == instance.Id).AnyAsync());
        Assert.IsType<ActivePostgresClusterLifecycle>((await LoadClusterAsync(cluster.Id)).Lifecycle);

        var preview = Assert.IsType<GitOperationPreview>(
            await PreviewAsync([AdoptionManifest("ResourceGroup", files), Spare]));
        Assert.Contains("PostgresCluster/database", Removed(preview));
    }

    [Fact]
    public async Task Plans_that_remove_or_replace_the_cluster_are_refused_and_name_only_the_instance()
    {
        var instance = SeaweedFSSnapshot("database", "Replicated");
        var cluster = await DeclareAsync(instance);
        var group = await DbContext.ResourceGroups.Find(item => item.Id == cluster.ResourceGroupId).SingleAsync();

        // The binding of the cluster's own credential leaves with the cluster, so it is not in the way.
        AssertBlockedByInstance(
            await PreviewAsync([AdoptionManifest("ResourceGroup", instance), Spare]),
            GitLifecycleBlockerManager.ThisSourceRemoved);
        AssertBlockedByInstance(
            await PreviewAsync([.. instance, Spare]),
            GitLifecycleBlockerManager.ThisSourceDeclared);
        AssertBlockedByInstance(
            await PreviewAsync(
                [.. Cluster(), .. instance, Spare],
                Replace("PostgresCluster", cluster.Name, cluster.Id)),
            GitLifecycleBlockerManager.ThisSourceDeclared);
        AssertBlockedByInstance(
            await PreviewAsync([.. Cluster(), .. instance, Spare], Replace("ResourceGroup", group.Name, group.Id)),
            GitLifecycleBlockerManager.ThisSourceDeclared);

        void AssertBlockedByInstance(object? outcome, GitLifecycleBlockerManager managedBy)
        {
            var rejected = Assert.IsType<GitPreviewRejected>(outcome);
            Assert.Equal(cluster.Id, rejected.Resource!.ResourceId);
            var blocker = Assert.Single(
                Assert.IsType<GitLifecycleDependencyRetained>(rejected.Failure).Blockers!.Items);
            Assert.Equal(new ResourceAddress("SeaweedFSService", "media"), blocker.Dependent.Address);
            Assert.Equal(managedBy, blocker.ManagedBy);
        }
    }

    [Fact]
    public async Task A_manual_cluster_does_not_block_the_source_of_its_instance_and_stays_adoptable()
    {
        var cluster = await SeedMetadataClusterAsync("shared-ha");
        var instance = SeaweedFSSnapshot("shared-ha", "Replicated");
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply([.. instance, Spare])).Status);

        var preview = Assert.IsType<GitOperationPreview>(await PreviewAsync(instance));

        Assert.Equal(["ResourceGroup/spare"], Removed(preview));
        var owner = await OwnerAsync();
        var page = await Services.GetRequiredService<GitAdoptionCandidates>()
            .ReadAsync(
                new ReadGitAdoptionCandidates(
                    new GitSourceIdentity(owner.TenantId, owner.Id),
                    "PostgresCluster",
                    new GitNamedCandidateSearch(cluster.Name),
                    new DeclarationAdoptionCandidatePageRequest(1, 50)),
                default);
        var candidate = Assert.Single(Assert.IsType<AdoptionCandidatePage>(page.Value).Items);
        Assert.Equal(cluster.Id, candidate.ResourceId);
        Assert.True(candidate.Selectable);
    }

    [Fact]
    public async Task A_managed_database_without_a_known_consumer_still_blocks_the_removal()
    {
        var cluster = await DeclareAsync();
        await ClaimAsync(cluster);

        var rejected = Assert.IsType<GitPreviewRejected>(await PreviewAsync([Spare]));

        Assert.Equal(cluster.Id, rejected.Resource!.ResourceId);
        Assert.Null(Assert.IsType<GitLifecycleDependencyRetained>(rejected.Failure).Blockers);
        Assert.IsType<GitOperationPreview>(await PreviewAsync(Cluster()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_managed_database_that_appears_after_the_preview_stops_the_removal(bool confirmed)
    {
        var cluster = await DeclareAsync();
        var preview = Assert.IsType<GitOperationPreview>(await PreviewAsync([Spare]));
        Assert.Contains("PostgresCluster/database", Removed(preview));

        if (confirmed)
        {
            var scheduled = Assert.IsType<GitLifecycleScheduled>(await ConfirmAsync(preview));
            await ClaimAsync(cluster);
            await ProcessAsync();
            await AssertRunStaleAsync(scheduled.RunId);
        }
        else
        {
            await ClaimAsync(cluster);
            Assert.IsType<GitPreviewStale>(await ConfirmAsync(preview));
        }

        await AssertClusterKeptAsync(cluster);
    }

    private static ManifestFile[] Cluster() => PostgresSnapshot(instances: 3)
        .Select(file => file with
        {
            Content = file.Content.Replace(
                "instances: 3",
                "instances: 3\n  replicationMode: SynchronousHa",
                StringComparison.Ordinal),
        })
        .ToArray();

    private static string[] Removed(GitOperationPreview preview) => preview.Operations
        .Where(item => item.Action == GitLifecycleAction.Remove)
        .Select(item => $"{item.Resource.Kind}/{item.Resource.Name}")
        .ToArray();

    private static GitPreviewReplacement Replace(
        string kind,
        string name,
        string id) => new([new GitReplacementSelection(new GitResourceIdentity(kind, name, id), kind, name)]);

    /// <summary>Declares the cluster, the spare group and <paramref name="consumers" /> in one source.</summary>
    private async Task<PostgresCluster> DeclareAsync(params ManifestFile[] consumers)
    {
        var cluster = await InitializePostgres([.. Cluster(), Spare]);
        if (consumers.Length > 0)
            Assert.Equal(
                RepositoryPipelineStatus.ConfigurationApplied,
                (await Apply([.. Cluster(), .. consumers, Spare])).Status);
        return await LoadClusterAsync(cluster.Id);
    }

    private Task<PostgresCluster> LoadClusterAsync(string id) =>
        PostgresResources.Find(item => item.Id == id).SingleAsync();

    private async Task<RepositorySource> OwnerAsync() => (await Services.GetRequiredService<GitRepositorySources>()
        .LoadAsync(Data.TenantId, source, default))!;

    private async Task<object?> PreviewAsync(ManifestFile[] files, GitPreviewIntent? intent = null)
    {
        var owner = await OwnerAsync();
        repository.Publish(owner.Repository.ExternalRepositoryId, files, "lifecycle");
        return (await Previews.CreateAsync(
            new CreateLifecyclePreview(
                new GitSourceIdentity(owner.TenantId, owner.Id),
                owner.Revision,
                intent ?? new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Remove)),
            default)).Value;
    }

    private async Task<object?> ConfirmAsync(GitOperationPreview preview) => (await Previews.ConfirmAsync(
        new ConfirmLifecyclePreview(preview.Source.Source, preview.Id, preview.Revision, Data.UserId),
        TestAuditActors.User,
        default)).Value;

    private Task ProcessAsync() => Services.GetRequiredService<RepositorySourceJob>()
        .ProcessAsync(new GitSourceIdentity(Data.TenantId, source), default);

    /// <summary>Ends the retention of the instance in the way of its runtime, without a Kubernetes cluster.</summary>
    private async Task PurgeAsync(SeaweedFSService instance)
    {
        var databases = Services.GetRequiredService<PostgresManagedDatabaseStateStore>();
        var purging = await databases.BeginPurgeAsync(
            Data.TenantId,
            new PostgresManagedDatabaseOwner(SeaweedFSResourceDeployment.ResourceType.Value, instance.Id),
            default);
        Assert.True(await databases.CompletePurgeAsync(purging.Value, default));
        await SeaweedFSInstances.ReplaceOneAsync(
            item => item.Id == instance.Id,
            instance with { Lifecycle = new DeletedSeaweedFSLifecycle(DateTime.UtcNow), ReservesName = false });
    }

    private async Task AssertRunStaleAsync(string runId)
    {
        var run = (await Services.GetRequiredService<GitRepositorySources>()
            .RunAsync(Data.TenantId, source, runId, default))!;
        Assert.Equal(GitRunCompletion.Blocked, Assert.IsType<GitRunFinished>(run.State).Completion);
        Assert.Contains(run.Diagnostics, item => item.Code == nameof(GitLifecycleApprovalStale));
    }

    private async Task AssertClusterKeptAsync(PostgresCluster cluster)
    {
        Assert.IsType<ActivePostgresClusterLifecycle>((await LoadClusterAsync(cluster.Id)).Lifecycle);
        Assert.Equal(
            ResourceDeploymentOperation.Apply,
            (await DbContext.ResourceDeployments.Find(item => item.ResourceId == cluster.Id).SingleAsync())
            .DesiredOperation);
        Assert.True((await Claims.Find(item => item.ClusterId == cluster.Id).SingleAsync()).IsActive);
    }

    private Task ClaimAsync(PostgresCluster cluster) =>
        ManagedDatabaseClaim.CreateAsync(Services, Fixture, Data, cluster.Id);
}
