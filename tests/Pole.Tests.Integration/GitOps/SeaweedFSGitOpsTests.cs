// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FSharp.Core;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.GitOps.Application.Jobs;
using Pole.Features.GitOps.Application.Lifecycle;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Postgres.Application.Common;
using Pole.Features.Postgres.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Endpoints.Services;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.Secrets.Domain;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceDeployments;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

[Collection(IntegrationTestCollection.Tenant3)]
public sealed class SeaweedFSGitOpsTests(
    MongoReplicaSetFixture fixture
) : DeclarativePipelineTestBase(fixture)
{
    private IMongoCollection<SeaweedFSService> Instances =>
        Fixture.Database.GetCollection<SeaweedFSService>("SeaweedFS");

    [Fact]
    public async Task Declared_instance_is_prepared_activated_repaired_and_protected_from_manual_changes()
    {
        await Fixture.PrepareNamedCatalogAsync();
        var files = Snapshot();

        var created = await Apply(files);

        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, created.Status);
        var instance = await Instances.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        Assert.IsType<ActiveSeaweedFSLifecycle>(instance.Lifecycle);
        Assert.Equal(SeaweedFSMode.SingleNode, instance.Spec.Mode);
        Assert.IsType<EmbeddedSeaweedFSMetadata>(instance.Spec.Metadata);
        Assert.True(instance.Tags.SetEquals(["media", "production"]));
        var placement = await DbContext.ResourceDeployments.Find(item => item.ResourceId == instance.Id).SingleAsync();
        Assert.IsNotType<PreparedResourceDeploymentState>(placement.State);
        Assert.Equal("seaweedfs-storage", (await DbContext.StorageProfiles
            .Find(item => item.Id == placement.ResolvedPlacement.Storage!.StorageProfileId)
            .SingleAsync()).TechnicalName);
        Assert.True(
            await Fixture.Database.GetCollection<Secret>("Secrets")
                .Find(item => item.TenantId == Data.TenantId && item.Id == instance.AdminSecretId)
                .AnyAsync());

        await Instances.ReplaceOneAsync(
            item => item.Id == instance.Id,
            instance with { Revision = instance.Revision + 1, Tags = ImmutableHashSet.Create("drift-private-value") });
        var repairedRun = await Apply(files);
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, repairedRun.Status);
        var repaired = await Instances.Find(item => item.Id == instance.Id).SingleAsync();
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
        Assert.Equal(repaired.Revision, (await Instances.Find(item => item.Id == instance.Id).SingleAsync()).Revision);
        Assert.Equal(events, await BusinessEvents());

        var detail = await ActivatorUtilities.CreateInstance<GetSeaweedFSServiceHandler>(Services)
            .HandleAsync(new GetSeaweedFSServiceRequest(instance.Id, instance.TenantId));
        Assert.NotNull(Assert.IsType<SeaweedFSServiceDto>(detail.Value).GitOps);
        var mutations = ActivatorUtilities.CreateInstance<SeaweedFSServiceMutations>(Services);
        Assert.Equal(
            SeaweedFSConflict.GitOwned,
            (await mutations.UpdateTagsAsync(
                instance.TenantId,
                instance.Id,
                repaired.Revision,
                ImmutableHashSet.Create("manual"),
                default)).Value);
        Assert.Equal(
            SeaweedFSConflict.GitOwned,
            (await mutations.DeleteAsync(instance.TenantId, instance.Id, repaired.Revision, default)).Value);
        Assert.Equal(events, await BusinessEvents());
    }

    [Fact]
    public async Task Single_node_instance_rejects_existing_metadata_before_any_write()
    {
        await Fixture.PrepareNamedCatalogAsync();

        var result = await Apply(Snapshot(metadata: "shared-database"));

        Assert.NotEqual(RepositoryPipelineStatus.ConfigurationApplied, result.Status);
        Assert.False(await Instances.Find(item => item.TenantId == Data.TenantId).AnyAsync());
    }

    [Fact]
    public async Task Confirmed_removal_starts_retained_deletion_instead_of_purging()
    {
        await Fixture.PrepareNamedCatalogAsync();
        var files = Snapshot();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        var instance = await Instances.Find(item => item.TenantId == Data.TenantId).SingleAsync();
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
                default)).Value);
        await Services.GetRequiredService<RepositorySourceJob>()
            .ProcessAsync(new GitSourceIdentity(owner.TenantId, owner.Id), default);

        var removed = await Instances.Find(item => item.Id == instance.Id).SingleAsync();
        var deleting = Assert.IsType<DeletingSeaweedFSLifecycle>(removed.Lifecycle);
        Assert.True(deleting.DeletionDeadlineUtc > deleting.RequestedAtUtc);
        Assert.True(removed.ReservesName);
    }

    [Fact]
    public async Task Replicated_instance_claims_its_existing_metadata_database_on_activation_once()
    {
        await Fixture.PrepareNamedCatalogAsync();
        var cluster = await SeedSynchronousHaClusterAsync("shared-ha");
        var files = Snapshot(metadata: "shared-ha", mode: "Replicated");

        var created = await Apply(files);

        Assert.Equal(
            RepositoryPipelineStatus.ConfigurationApplied,
            created.Status);
        var instance = await Instances.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        Assert.IsType<ActiveSeaweedFSLifecycle>(instance.Lifecycle);
        Assert.Equal(cluster.Id, Assert.IsType<ExistingPostgresSeaweedFSMetadata>(instance.Spec.Metadata).PostgresId);
        var claims = Services.GetRequiredService<IMongoCollection<PostgresManagedDatabase>>();
        var claim = Assert.Single(await claims.Find(item => item.TenantId == Data.TenantId).ToListAsync());
        Assert.Equal(instance.Id, claim.Owner.ResourceId);
        Assert.Equal(cluster.Id, claim.ClusterId);

        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        Assert.Single(await claims.Find(item => item.TenantId == Data.TenantId).ToListAsync());
    }

    private async Task<PostgresCluster> SeedSynchronousHaClusterAsync(string name)
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("pg-host"));
        var cluster = PostgresCluster.Create(
            group.TenantId,
            name,
            group.Id,
            17,
            NamedCatalogTestData.PostgresStorageProfileId,
            new CreatePostgresClusterOptions(
                FSharpOption<string>.Some(ObjectId.GenerateNewId().ToString()),
                3,
                10,
                PostgresReplicationMode.SynchronousHa));
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        await Services.GetRequiredService<IMongoCollection<PostgresCluster>>().InsertOneAsync(session, cluster);
        Assert.IsType<RegisteredResource>(
            (await Services.GetRequiredService<IResourceRegistrar>()
                .RegisterAsync(
                    new RegisterResourceRequest(
                        group.TenantId,
                        group.Id,
                        new ResourceRegistrationDescriptor(PostgresResourceDeployment.ResourceType, cluster.Id, name)),
                    session)).Value);
        var placement = ResolvedResourcePlacement.Create(
            ObjectId.GenerateNewId().ToString(),
            TestData.DefaultDeploymentTargetId,
            $"managed-{group.Id}",
            1,
            1,
            ResolvedIngressConfiguration.Create("traefik", "letsencrypt-prod"),
            null,
            ResourceDeploymentTestData.Compute(),
            DateTime.UtcNow);
        await DbContext.ResourceDeployments.InsertOneAsync(
            session,
            ResourceDeploymentFactory.Create(
                group.TenantId,
                PostgresResourceDeployment.ResourceType,
                cluster.Id,
                group.Id,
                group.DefaultIsolationScopeId,
                placement,
                ResourcePlacementCapability.SingleTarget,
                true,
                ResourceDeploymentFactory.DefaultOptions with { FixedReplicas = 3 }));
        await session.CommitTransactionAsync();
        return cluster;
    }

    private static ManifestFile[] Snapshot(string? metadata = null, string mode = "SingleNode") =>
    [
        new(
            "seaweedfs.yaml",
            $$"""
              apiVersion: pole.io/v1alpha1
              kind: SeaweedFSService
              metadata:
                name: media
              spec:
                resourceGroup: objects
                placement:
                  deploymentTarget: lab
                  computeProfile: { name: small, revision: 1 }
                mode: {{mode}}
                storage:
                  sizeGb: 10
                  profile: { name: seaweedfs-storage, revision: 1 }
                {{(metadata is null ? "" : $"metadata: {{ postgresCluster: {metadata} }}")}}
                tags: [production, media]
              ---
              apiVersion: pole.io/v1alpha1
              kind: ResourceGroup
              metadata:
                name: objects
              spec:
                description: Object storage
                tags: []
              """),
    ];
}
