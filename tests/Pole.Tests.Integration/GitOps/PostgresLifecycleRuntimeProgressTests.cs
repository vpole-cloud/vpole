// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.Audit.Domain;
using Pole.Features.GitOps.Domain;
using Pole.Features.Postgres.Application.Clusters;
using Pole.Features.Postgres.Application.Commands;
using Pole.Features.Postgres.Application.Lifecycle;
using Pole.Features.Postgres.Domain;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceConnections;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

[Collection(IntegrationTestCollection.Tenant2)]
public sealed class PostgresLifecycleRuntimeProgressTests(
    MongoReplicaSetFixture fixture
) : DeclarativePipelineTestBase(fixture)
{
    [Theory]
    [InlineData("complete")]
    [InlineData("fail")]
    [InlineData("reference-only")]
    public async Task Postgres_removal_accepts_active_runtime_progress_after_its_grant_receipt(string progress)
    {
        var run = await RemovePostgresDuringRuntimeAsync(progress, null);
        Assert.True(run.State is GitRunWaitingCleanup, string.Join(",", run.Diagnostics.Select(item => item.Code)));
        var cluster = await PostgresResources.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        Assert.IsType<DeletingPostgresClusterLifecycle>(cluster.Lifecycle);
        var deletion = Assert.Single(
            await Fixture.Database.AuditRecordsForAsync(Data.TenantId, cluster.Id),
            record => record.ActionId == "pole/postgresql.deletion-requested");
        Assert.Equal(new AutomationAuditActorRecord("pole/gitops-source", source, run.Id, null), deletion.Actor);
        Assert.True(
            await Services.GetRequiredService<IMongoCollection<GitOperationReceipt>>()
                .Find(item =>
                    item.RunId == run.Id && item.Kind == "PostgresCluster" &&
                    item.Lifecycle!.Step == GitLifecycleStep.BeginRemoval)
                .AnyAsync());
    }

    [Theory]
    [InlineData("root-configuration")]
    [InlineData("root-revision")]
    [InlineData("planning-fence")]
    [InlineData("placement-configuration")]
    [InlineData("generation")]
    [InlineData("resource-revision")]
    [InlineData("reference")]
    [InlineData("ownership")]
    [InlineData("source")]
    public async Task Postgres_runtime_progress_does_not_authorize_configuration_or_dependency_changes(string change)
    {
        var run = await RemovePostgresDuringRuntimeAsync("complete", change);
        var cluster = await PostgresResources.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        Assert.IsNotType<DeletingPostgresClusterLifecycle>(cluster.Lifecycle);
        Assert.DoesNotContain(
            await Fixture.Database.AuditRecordsForAsync(Data.TenantId, cluster.Id),
            record => record.ActionId == "pole/postgresql.deletion-requested");
        AssertRuntimeApprovalStopped(run, change);
        Assert.False(
            await Services.GetRequiredService<IMongoCollection<GitOperationReceipt>>()
                .Find(item => item.RunId == run.Id && item.Kind == "PostgresCluster")
                .AnyAsync());
    }

    /// <summary>
    ///     The run waits for the erasure, also when it looks while the removal runs. The preview names "Erase now" as the
    ///     way to go on sooner, so a user may do that with a cluster of Git, but not restore it.
    /// </summary>
    [Fact]
    public async Task Waiting_removal_of_a_cluster_finishes_after_the_user_erased_it()
    {
        var waiting = await RemovePostgresDuringRuntimeAsync("complete", null);
        var deleted = await PostgresResources.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        await AssertStillWaitingAsync(waiting);
        Assert.Equal(
            PostgresCommandError.NewConflict(deleted.Id, PostgresMutationConflictReason.GitOwnedConfiguration),
            Assert.IsType<PostgresCommandOutcome.PostgresCommandRefused>(
                    await Services.SendAsUserAsync(Data, new RestorePostgres(Data.TenantId, deleted.Name, null)))
                .Item);

        Assert.IsType<PostgresCommandOutcome.PostgresCommandSaved>(
            await Services.SendAsUserAsync(Data, new ErasePostgres(Data.TenantId, deleted.Name, null)));
        await AssertStillWaitingAsync(waiting);
        await StartPostgresErasureAsync();
        Assert.IsType<PurgingPostgresClusterLifecycle>(
            (await PostgresResources.Find(item => item.Id == deleted.Id).SingleAsync()).Lifecycle);
        await AssertStillWaitingAsync(waiting);
        await ConfirmPlacementRemovalAsync(deleted.Id);
        await Services.GetRequiredService<FinalizePostgresClusterDeletion>()
            .Invoke(deleted.TenantId, deleted.Id, default);
        Assert.Equal(0, await PostgresResources.CountDocumentsAsync(item => item.Id == deleted.Id));

        var finished = await ContinueAsync(waiting);

        Assert.True(
            finished.State is GitRunFinished { Completion: GitRunCompletion.ConfigurationApplied },
            $"{finished.State}: {string.Join(",", finished.Diagnostics.Select(item => item.Code))}");
    }

    /// <summary>The run accepts only the steps of the deletion that it started.</summary>
    [Fact]
    public async Task Waiting_removal_of_a_cluster_is_stale_after_another_change()
    {
        var waiting = await RemovePostgresDuringRuntimeAsync("complete", null);
        await PostgresResources.UpdateOneAsync(
            item => item.TenantId == Data.TenantId,
            Builders<PostgresCluster>.Update.Inc(item => item.Revision, 1));

        var stopped = await ContinueAsync(waiting);

        Assert.True(stopped.State is GitRunFinished { Completion: GitRunCompletion.Blocked });
        Assert.Contains(stopped.Diagnostics, item => item.Code == "GitLifecycleApprovalStale");
    }
}
