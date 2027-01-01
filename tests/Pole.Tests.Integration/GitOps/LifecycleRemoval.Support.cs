// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.GitOps.Application.Jobs;
using Pole.Features.GitOps.Application.Lifecycle;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Postgres.Application.Lifecycle;
using Pole.Features.Postgres.Domain;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

public abstract partial class DeclarativePipelineTestBase
{
    /// <summary>
    ///     Publishes <paramref name="remaining" />, confirms the removal of every other declaration of the
    ///     source and processes the scheduled lifecycle run.
    /// </summary>
    private protected Task<GitReconciliationRun> ConfirmRemovalAsync(ManifestFile[] remaining, string commit) =>
        ConfirmLifecycleAsync(remaining, commit, new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Remove));

    /// <summary>Publishes <paramref name="files" /> and returns the plan of <paramref name="intent" />, or why not.</summary>
    private protected async Task<object?> PlanAsync(
        GitPreviewIntent intent,
        ManifestFile[] files,
        string commit = "planned")
    {
        var owner = (await Services.GetRequiredService<GitRepositorySources>()
            .LoadAsync(Data.TenantId, source, default))!;
        repository.Publish(owner.Repository.ExternalRepositoryId, files, commit);
        return (await Services.GetRequiredService<GitLifecyclePreviews>()
            .CreateAsync(
                new CreateLifecyclePreview(new GitSourceIdentity(owner.TenantId, owner.Id), owner.Revision, intent),
                default)).Value;
    }

    /// <summary>
    ///     Publishes <paramref name="files" />, confirms the preview of <paramref name="intent" /> and processes the
    ///     scheduled lifecycle run.
    /// </summary>
    private protected async Task<GitReconciliationRun> ConfirmLifecycleAsync(
        ManifestFile[] files,
        string commit,
        GitPreviewIntent intent)
    {
        var sources = Services.GetRequiredService<GitRepositorySources>();
        var owner = (await sources.LoadAsync(Data.TenantId, source, default))!;
        var preview = Assert.IsType<GitOperationPreview>(await PlanAsync(intent, files, commit));
        var scheduled = Assert.IsType<GitLifecycleScheduled>(
            (await Services.GetRequiredService<GitLifecyclePreviews>()
                .ConfirmAsync(
                    new ConfirmLifecyclePreview(
                        new GitSourceIdentity(owner.TenantId, owner.Id),
                        preview.Id,
                        preview.Revision,
                        Data.UserId),
                    TestAuditActors.User,
                    default)).Value);
        await Services.GetRequiredService<RepositorySourceJob>()
            .ProcessAsync(new GitSourceIdentity(owner.TenantId, owner.Id), default);
        return (await sources.RunAsync(owner.TenantId, owner.Id, scheduled.RunId, default))!;
    }

    /// <summary>The reconciler confirms that nothing exists on the target.</summary>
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

    /// <summary>Processes a run that waits for a removal, as after its delay.</summary>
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

    private protected async Task FinalizePostgresAsync(PostgresCluster cluster)
    {
        await ErasePostgresAsync(cluster.Name);
        await ConfirmPlacementRemovalAsync(cluster.Id);
        await Services.GetRequiredService<FinalizePostgresClusterDeletion>()
            .Invoke(cluster.TenantId, cluster.Id, default);
    }

    private protected static string Describe(object? outcome) => outcome switch
    {
        GitPreviewRejected rejected => $"{rejected.Resource}: {rejected.Failure}",
        GitReconciliationRun run =>
            $"{run.State}: {string.Join(", ", run.Diagnostics.Select(item => item.ToString()))}",
        _ => outcome?.ToString() ?? "no outcome",
    };
}
