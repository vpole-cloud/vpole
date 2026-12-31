// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Application.Jobs;
using Pole.Features.GitOps.Application.Lifecycle;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Postgres.Application.Commands;
using Pole.Features.Postgres.Application.Common;
using Pole.Features.Postgres.Application.Lifecycle;
using Pole.Features.Postgres.Domain;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceConnections;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

public abstract partial class DeclarativePipelineTestBase
{
    private protected async Task<GitReconciliationRun> RemovePostgresDuringRuntimeAsync(string progress, string? change)
    {
        await SeedPostgresPlanningCatalog();
        var files = PostgresSnapshot();
        var postgres = await InitializePostgres(files);
        await PrepareLifecycleRuntimePlacementAsync(postgres.Id);
        var sources = Services.GetRequiredService<GitRepositorySources>();
        var owner = (await sources.LoadAsync(Data.TenantId, source, default))!;
        repository.Publish(
            owner.Repository.ExternalRepositoryId,
            [
                AdoptionManifest("ResourceGroup", files), AdoptionManifest("IsolationScope", files),
                AdoptionManifest("Secret", files),
            ],
            "remove-postgres");
        var previews = Services.GetRequiredService<GitLifecyclePreviews>();
        var preview = Assert.IsType<GitOperationPreview>(
            (await previews.CreateAsync(
                new CreateLifecyclePreview(
                    new GitSourceIdentity(owner.TenantId, owner.Id),
                    owner.Revision,
                    new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Remove)),
                default)).Value);
        await AssertManagedLifecycleVersionAsync(owner, preview, "PostgresCluster", postgres.Name, postgres.Id);
        var scheduled = Assert.IsType<GitLifecycleScheduled>(
            (await previews.ConfirmAsync(
                new ConfirmLifecyclePreview(
                    new GitSourceIdentity(owner.TenantId, owner.Id),
                    preview.Id,
                    preview.Revision,
                    Data.UserId),
                TestAuditActors.User,
                default)).Value);
        var advanced = false;
        repository.BeforeAccess = async () =>
        {
            if (advanced || !await Services.GetRequiredService<IMongoCollection<GitOperationReceipt>>()
                    .Find(item => item.RunId == scheduled.RunId && item.Kind == "SecretBinding" && item.Blocker == null)
                    .AnyAsync())
                return;
            advanced = true;
            await AdvanceLifecycleRuntimeAsync(postgres.Id, progress);
            if (change == "root-configuration")
                await PostgresResources.UpdateOneAsync(
                    item => item.Id == postgres.Id,
                    Builders<PostgresCluster>.Update.Set(item => item.Spec.Instances, postgres.Spec.Instances + 1));
            else if (change is "root-revision" or "planning-fence")
                await PostgresResources.UpdateOneAsync(
                    item => item.Id == postgres.Id,
                    change == "root-revision"
                        ? Builders<PostgresCluster>.Update.Inc(item => item.Revision, 1)
                        : Builders<PostgresCluster>.Update.Inc(item => item.PlanningFence, 1));
            else if (change == "reference")
                await Services.ConnectAsync(
                    Data,
                    "manual-postgres",
                    new ResourceReference("PostgresCluster", postgres.Name),
                    new ResourceReference("PostgresCluster", postgres.Name),
                    "postgres");
            else
                await ChangeRuntimeApprovalAsync(change, owner, postgres.Id);
        };
        await Services.GetRequiredService<RepositorySourceJob>()
            .ProcessAsync(new GitSourceIdentity(owner.TenantId, owner.Id), default);
        Assert.True(advanced);
        repository.BeforeAccess = null;
        return (await sources.RunAsync(owner.TenantId, owner.Id, scheduled.RunId, default))!;
    }

    /// <summary>A user ends the time to restore a deleted cluster, and the removal of its data starts.</summary>
    private protected async Task ErasePostgresAsync(string name)
    {
        Assert.True(
            (await Services.SendAsUserAsync(Data, new ErasePostgres(Data.TenantId, name, null)))
            .IsPostgresCommandSaved);
        await StartPostgresErasureAsync();
    }

    /// <summary>The retention job starts the removal of every cluster whose time to restore has ended.</summary>
    private protected async Task StartPostgresErasureAsync()
    {
        using var scope = Services.CreateScope();
        await ActivatorUtilities.CreateInstance<PostgresRetentionJob>(scope.ServiceProvider)
            .ProcessAsync(CancellationToken.None);
    }

    private protected async Task PrepareLifecycleRuntimePlacementAsync(string resourceId)
    {
        foreach (var cell in await DbContext.RuntimeCells.Find(item => item.TenantId == Data.TenantId).ToListAsync())
            await DbContext.RuntimeCells.ReplaceOneAsync(
                item => item.Id == cell.Id,
                cell.MarkReady(cell.DesiredGeneration, DateTime.UtcNow));
        var placement = await DbContext.ResourceDeployments.Find(item => item.ResourceId == resourceId).SingleAsync();
        await DbContext.ResourceDeployments.ReplaceOneAsync(
            item => item.Id == placement.Id,
            placement.RequestReconciliation(placement.ResolvedPlacement, true, placement.UpdatedAtUtc));
    }

    private protected async Task AdvanceLifecycleRuntimeAsync(string resourceId, string progress)
    {
        var placement = await DbContext.ResourceDeployments.Find(item => item.ResourceId == resourceId).SingleAsync();
        if (progress == "reference-only")
        {
            await DbContext.ResourceDeployments.UpdateOneAsync(
                item => item.Id == placement.Id,
                Builders<ResourceDeployment>.Update.Inc(item => item.ReferenceFence, 1));
            return;
        }

        var at = placement.UpdatedAtUtc;
        var claim = Id();
        var started = placement.Start(
            placement.DesiredGeneration,
            ResourceDeploymentOperation.Apply,
            claim,
            at,
            at.AddMinutes(1));
        var observed = progress == "fail"
            ? started.Fail(
                started.DesiredGeneration,
                ResourceDeploymentOperation.Apply,
                claim,
                "FixtureApplyFailed",
                "Fixture runtime failure",
                false,
                at,
                at.AddMinutes(2))
            : started.Complete(started.DesiredGeneration, ResourceDeploymentOperation.Apply, claim, [], at);
        Assert.Equal(placement.DesiredGeneration, observed.DesiredGeneration);
        Assert.Equal(placement.ResourceRevision, observed.ResourceRevision);
        Assert.Equal(placement.ReferenceFence, observed.ReferenceFence);
        Assert.Equal(placement.Revision + 2, observed.Revision);
        await DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == placement.Id, observed);
    }

    private protected async Task AssertManagedLifecycleVersionAsync(
        RepositorySource owner,
        GitOperationPreview preview,
        string kind,
        string name,
        string resourceId)
    {
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        var provider = Services.GetServices<IDeclarativeResourceLifecycleProvider>().Single(item => item.Kind == kind);
        var snapshot = Assert.IsType<GitLifecycleResourceSnapshot>(
            (await provider.ReadLifecycleAsync(
                new ReadLifecycleResourceRequest(
                    owner.TenantId,
                    new GitLifecycleResourceReference(new ResourceAddress(kind, name), resourceId)),
                session,
                default)).Value);
        Assert.Equal(GitLifecycleVersionSemantics.ManagedConfiguration, snapshot.VersionSemantics);
        var action = Assert.Single(preview.Operations, item => item.Resource.ResourceId == resourceId);
        var reader = Services.GetRequiredService<GitLifecyclePreviewReferences>();
        var placement = await DbContext.ResourceDeployments
            .Find(session, item => item.ResourceId == resourceId)
            .SingleAsync();
        foreach (var effect in new[]
                 {
                     GitLifecycleAction.Remove, GitLifecycleAction.Replace,
                     GitLifecycleAction.Detach, GitLifecycleAction.Retain,
                 })
        {
            var observed = (await reader.PreconditionsAsync(
                new ReadGitPreviewPreconditions(preview.Source, action with { Action = effect }, preview.References),
                session,
                default))!;
            Assert.DoesNotContain(observed.Versions, item => item.DocumentId == $"ResourceDeployment/{placement.Id}");
            Assert.Contains(
                observed.Versions,
                item => item.DocumentId == $"ResourceDeployment/{placement.Id}/DesiredGeneration" &&
                    item.Revision == placement.DesiredGeneration);
            Assert.Contains(
                observed.Versions,
                item => item.DocumentId == $"ResourceDeployment/{placement.Id}/ResourceRevision" &&
                    item.Revision == placement.ResourceRevision);
        }

        var strict = (await reader.PreconditionsAsync(
            new ReadGitPreviewPreconditions(
                preview.Source,
                action with { Action = GitLifecycleAction.Apply },
                preview.References),
            session,
            default))!;
        Assert.Contains(
            strict.Versions,
            item => item.DocumentId == $"ResourceDeployment/{placement.Id}" && item.Revision == placement.Revision);
        await session.CommitTransactionAsync();
    }

    private protected async Task ChangeRuntimeApprovalAsync(
        string? change,
        RepositorySource owner,
        string resourceId)
    {
        if (change is null)
            return;
        if (change == "ownership")
        {
            await Inventory.UpdateOneAsync(
                item => item.ResourceId == resourceId,
                Builders<ManagedDeclaration>.Update.Set(item => item.SourceId, Id()));
        }
        else if (change == "source")
        {
            await Services.GetRequiredService<GitRepositorySources>()
                .ChangePolicyAsync(
                    new ChangeGitSourcePolicy(
                        owner.TenantId,
                        owner.Id,
                        owner.Revision,
                        new GitSyncPolicy(TimeSpan.FromMinutes(6)),
                        owner.Prune),
                    TestAuditActors.User,
                    default);
        }
        else
        {
            var update = change switch
            {
                "placement-configuration" => Builders<ResourceDeployment>.Update.Set(
                    item => item.ResolvedPlacement.Compute.Limits.CpuMillis,
                    9999),
                "generation" => Builders<ResourceDeployment>.Update.Inc(item => item.DesiredGeneration, 1),
                "resource-revision" => Builders<ResourceDeployment>.Update.Inc(item => item.ResourceRevision, 1),
                _ => throw new ArgumentOutOfRangeException(nameof(change)),
            };
            await DbContext.ResourceDeployments.UpdateOneAsync(item => item.ResourceId == resourceId, update);
        }
    }

    private protected static void AssertRuntimeApprovalStopped(GitReconciliationRun run, string change)
    {
        var finished = Assert.IsType<GitRunFinished>(run.State);
        if (change == "source")
        {
            Assert.Equal(GitRunCompletion.Superseded, finished.Completion);
        }
        else
        {
            Assert.Equal(GitRunCompletion.Blocked, finished.Completion);
            Assert.Contains(run.Diagnostics, item => item.Code == nameof(GitLifecycleApprovalStale));
        }
    }

    /// <summary>Records what the reconciler does when nothing of the resource runs any more.</summary>
    private protected async Task ConfirmPlacementRemovalAsync(string resourceId)
    {
        var removing = await DbContext.ResourceDeployments.Find(item => item.ResourceId == resourceId).SingleAsync();
        Assert.Equal(ResourceDeploymentOperation.Delete, removing.DesiredOperation);
        await DbContext.ResourceDeployments.ReplaceOneAsync(
            item => item.Id == removing.Id,
            removing with
            {
                State = new DeletedResourceDeploymentState(removing.DesiredGeneration, DateTime.UtcNow),
                ObservedGeneration = removing.DesiredGeneration,
            });
    }

    private protected async Task AssertStillWaitingAsync(GitReconciliationRun run)
    {
        var current = await ContinueAsync(run);
        Assert.True(
            current.State is GitRunWaitingCleanup,
            $"{current.State}: {string.Join(",", current.Diagnostics.Select(item => item.Code))}");
    }

    private protected async Task<GitReconciliationRun> ContinueAsync(GitReconciliationRun run)
    {
        var runs = Fixture.Database.GetCollection<GitReconciliationRun>("GitReconciliationRuns");
        await runs.UpdateOneAsync(
            item => item.Id == run.Id,
            Builders<GitReconciliationRun>.Update.Set(
                item => item.State,
                new GitRunWaitingCleanup(1, DateTime.UtcNow.AddMinutes(-1))));
        await Services.GetRequiredService<RepositorySourceJob>()
            .ProcessAsync(new GitSourceIdentity(Data.TenantId, source), default);
        return await runs.Find(item => item.Id == run.Id).SingleAsync();
    }
}
