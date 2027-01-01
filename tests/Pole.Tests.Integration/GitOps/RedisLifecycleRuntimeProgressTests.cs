// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Audit.Domain;
using Pole.Features.GitOps.Application.Jobs;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Domain;
using Pole.Features.RedisServices.Application.Commands;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Application.Lifecycle;
using Pole.Features.RedisServices.Application.Services;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Mediator;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

[Collection(IntegrationTestCollection.Tenant2)]
public sealed class RedisLifecycleRuntimeProgressTests(
    MongoReplicaSetFixture fixture
) : DeclarativePipelineTestBase(fixture)
{
    [Theory]
    [InlineData("complete")]
    [InlineData("fail")]
    [InlineData("reference-only")]
    public async Task Redis_removal_accepts_active_runtime_progress_after_confirmation(string progress)
    {
        var run = await RemoveRedisDuringRuntimeAsync(progress, null);
        Assert.True(run.State is GitRunWaitingCleanup, string.Join(",", run.Diagnostics.Select(item => item.Code)));
        var redis = await RedisResources.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        Assert.IsType<DeletingRedisLifecycle>(redis.Lifecycle);
        var deletion = Assert.Single(
            await Fixture.Database.AuditRecordsForAsync(Data.TenantId, redis.Id),
            record => record.ActionId == "pole/redis.deletion-requested");
        Assert.Equal(new AutomationAuditActorRecord("pole/gitops-source", source, run.Id, null), deletion.Actor);
        Assert.True(
            await Services.GetRequiredService<IMongoCollection<GitOperationReceipt>>()
                .Find(item =>
                    item.RunId == run.Id && item.Kind == "RedisService" &&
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
    public async Task Redis_runtime_progress_does_not_authorize_configuration_or_dependency_changes(string change)
    {
        var run = await RemoveRedisDuringRuntimeAsync("complete", change);
        var redis = await RedisResources.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        Assert.IsNotType<DeletingRedisLifecycle>(redis.Lifecycle);
        Assert.DoesNotContain(
            await Fixture.Database.AuditRecordsForAsync(Data.TenantId, redis.Id),
            record => record.ActionId == "pole/redis.deletion-requested");
        AssertRuntimeApprovalStopped(run, change);
        Assert.False(
            await Services.GetRequiredService<IMongoCollection<GitOperationReceipt>>()
                .Find(item => item.RunId == run.Id && item.Kind == "RedisService")
                .AnyAsync());
    }

    /// <summary>
    ///     The run waits for the erasure, also when it looks while the removal runs. The preview names "Erase now" as the
    ///     way to go on sooner, so a user may do that with a service of Git, but not restore it.
    /// </summary>
    [Fact]
    public async Task Waiting_removal_of_a_redis_finishes_after_the_user_erased_it()
    {
        var waiting = await RemoveRedisDuringRuntimeAsync("complete", null);
        var deleted = await RedisResources.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        await AssertStillWaitingAsync(waiting);
        Assert.IsType<RedisGitOwnedConfiguration>(
            Assert.IsType<RedisCommandError>((await SendAsync(new RestoreRedis(Data.TenantId, deleted.Name))).Value)
                .Value);

        Assert.IsType<RedisSaved>((await SendAsync(new EraseRedis(Data.TenantId, deleted.Name))).Value);
        await AssertStillWaitingAsync(waiting);
        await RunRetentionAsync();
        Assert.IsType<PurgingRedisLifecycle>(
            (await RedisResources.Find(item => item.Id == deleted.Id).SingleAsync()).Lifecycle);
        await AssertStillWaitingAsync(waiting);
        await ConfirmPlacementRemovalAsync(deleted.Id);
        Assert.IsType<RedisDeletionFinalized>(
            (await Services.GetRequiredService<FinalizeRedisDeletion>()(deleted.TenantId, deleted.Id)).Value);

        var finished = await ContinueAsync(waiting);

        Assert.True(
            finished.State is GitRunFinished { Completion: GitRunCompletion.ConfigurationApplied },
            $"{finished.State}: {string.Join(",", finished.Diagnostics.Select(item => item.Code))}");
    }

    /// <summary>A replacement creates the new Redis only after the old one is erased, and "Erase now" ends the wait.</summary>
    [Fact]
    public async Task Waiting_replacement_creates_the_new_redis_after_the_user_erased_the_old_one()
    {
        await SeedRedisPlanningCatalog();
        var files = RedisSnapshot();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        var old = await RedisResources.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        var waiting = await ConfirmLifecycleAsync(
            files,
            "replace-redis",
            new GitPreviewReplacement(
            [
                new GitReplacementSelection(
                    new GitResourceIdentity("RedisService", old.Name, old.Id),
                    "RedisService",
                    old.Name),
            ]));
        Assert.IsType<GitRunWaitingCleanup>(waiting.State);

        Assert.IsType<RedisSaved>((await SendAsync(new EraseRedis(Data.TenantId, old.Name))).Value);
        await RunRetentionAsync();
        await ConfirmPlacementRemovalAsync(old.Id);
        await AssertStillWaitingAsync(waiting);
        Assert.Equal(1, await RedisResources.CountDocumentsAsync(item => item.TenantId == Data.TenantId));
        Assert.IsType<RedisDeletionFinalized>(
            (await Services.GetRequiredService<FinalizeRedisDeletion>()(old.TenantId, old.Id)).Value);

        var finished = await ContinueAsync(waiting);

        Assert.True(
            finished.State is GitRunFinished { Completion: GitRunCompletion.ConfigurationApplied },
            $"{finished.State}: {string.Join(",", finished.Diagnostics.Select(item => item.Code))}");
        var created = await RedisResources.Find(item => item.TenantId == Data.TenantId && item.Id != old.Id)
            .SingleAsync();
        Assert.Equal(old.Name, created.Name);
        Assert.IsType<ActiveRedisLifecycle>(created.Lifecycle);
    }

    /// <summary>The run accepts only the steps of the deletion that it started.</summary>
    [Fact]
    public async Task Waiting_removal_of_a_redis_is_stale_after_another_change()
    {
        var waiting = await RemoveRedisDuringRuntimeAsync("complete", null);
        await RedisResources.UpdateOneAsync(
            item => item.TenantId == Data.TenantId,
            Builders<Redis>.Update.Inc(item => item.Revision, 1));

        var stopped = await ContinueAsync(waiting);

        Assert.True(stopped.State is GitRunFinished { Completion: GitRunCompletion.Blocked });
        Assert.Contains(stopped.Diagnostics, item => item.Code == "GitLifecycleApprovalStale");
    }

    private async Task<RedisCommandOutcome> SendAsync(IMediatorRequest<RedisCommandOutcome> command)
    {
        using var scope = Services.CreateScope();
        scope.ServiceProvider
            .GetRequiredService<ActorContext>()
            .Establish(new UserActor(Data.User.UserId, Data.User.Email, IsPlatformAdministrator: false));
        var result = await scope.ServiceProvider.GetRequiredService<IMediator>().Send(command);
        return Assert.IsType<RedisCommandOutcome>(result.Value);
    }

    private async Task RunRetentionAsync()
    {
        using var scope = Services.CreateScope();
        await ActivatorUtilities.CreateInstance<RedisRetentionJob>(scope.ServiceProvider)
            .ProcessAsync(CancellationToken.None);
    }
}
