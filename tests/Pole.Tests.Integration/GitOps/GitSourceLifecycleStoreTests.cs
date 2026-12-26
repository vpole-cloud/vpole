// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Audit.Contracts;
using Pole.Features.GitOps.Application;
using Pole.Features.GitOps.Application.Runs;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

[Collection(IntegrationTestCollection.Global4)]
public sealed class GitSourceLifecycleStoreTests(
    MongoReplicaSetFixture fixture
) : IsolatedMediatorIntegrationTestBase(fixture)
{
    private GitRepositorySources Sources => Services.GetRequiredService<GitRepositorySources>();
    private GitSourceLifecycleStore Lifecycle => Services.GetRequiredService<GitSourceLifecycleStore>();
    private GitRunStore Runs => Services.GetRequiredService<GitRunStore>();

    private IMongoCollection<RepositorySource> Documents =>
        Services.GetRequiredService<IMongoCollection<RepositorySource>>();

    private IMongoCollection<ManagedDeclaration> Inventory =>
        Services.GetRequiredService<IMongoCollection<ManagedDeclaration>>();

    protected override void ConfigureServices(IServiceCollection services) =>
        services.AddSingleton<IRepositorySnapshotProvider>(new TestRepositorySnapshots("Example"));

    [Fact]
    public async Task Pause_interrupts_detaching_source_and_retains_remaining_ownership()
    {
        var source = await Create();
        var detaching = source.BeginDetach();
        await Documents.ReplaceOneAsync(item => item.Id == source.Id, detaching);
        await Inventory.InsertOneAsync(Ownership(source));
        var paused = Assert.IsType<RepositorySource>(
            (await Lifecycle.PauseAsync(Activity(detaching), TestAuditActors.User, default)).Value);
        Assert.Equal(GitSourceActivity.Paused, paused.Activity);
        Assert.Equal(detaching.Revision + 1, paused.Revision);
        var state = await Sources.StateAsync(source.TenantId, source.Id, default);
        Assert.Null(state.CurrentRun);
        Assert.Equal(state.RequestedGeneration, state.CompletedGeneration);
        Assert.Equal(1, await Inventory.CountDocumentsAsync(_ => true));
    }

    [Fact]
    public async Task Pause_supersedes_live_claim_and_clears_pending_without_releasing_ownership()
    {
        var source = await Create();
        var claim = Assert.IsType<GitWorkClaim>(
            (await Runs.ClaimAsync(new GitSourceIdentity(source.TenantId, source.Id), "worker", default)).Value);
        await Inventory.InsertOneAsync(Ownership(source));
        await Sources.RequestSyncAsync(Command(source), TestAuditActors.User, default);
        var paused = Assert.IsType<RepositorySource>(
            (await Lifecycle.PauseAsync(Activity(source), TestAuditActors.User, default)).Value);
        Assert.Equal(GitSourceActivity.Paused, paused.Activity);
        Assert.Equal(2, paused.Revision);
        var state = await Sources.StateAsync(source.TenantId, source.Id, default);
        Assert.Null(state.CurrentRun);
        Assert.Equal(state.RequestedGeneration, state.CompletedGeneration);
        Assert.True(state.Fence > claim.Handle.Stamp.Fence);
        Assert.Null(state.Pending.RetryOfRunId);
        Assert.Equal(1, await Inventory.CountDocumentsAsync(_ => true));
        Assert.False(await Runs.HeartbeatAsync(claim.Handle, default));
        Assert.False(await Runs.PinAsync(claim.Handle, new string('a', 40), default));
        var old = await Sources.RunAsync(source.TenantId, source.Id, claim.Run.Id, default);
        Assert.Equal(GitRunCompletion.Superseded, Assert.IsType<GitRunFinished>(old!.State).Completion);
        Assert.IsType<GitNoWorkAvailable>(
            (await Runs.ClaimAsync(new GitSourceIdentity(source.TenantId, source.Id), "stale-job", default)).Value);
        Assert.IsType<GitSourceInactive>(
            (await Sources.RequestSyncAsync(Command(paused), TestAuditActors.User, default)).Value);
        Assert.IsType<GitSourceInactive>(
            (await Sources.RetryAsync(
                new RetryGitSourceCommand(Command(paused), claim.Run.Id),
                TestAuditActors.User,
                default)).Value);
    }

    [Fact]
    public async Task Resume_schedules_fresh_input_with_actor_audit_and_no_old_retry()
    {
        var source = await Create();
        var paused = Assert.IsType<RepositorySource>(
            (await Lifecycle.PauseAsync(Activity(source), TestAuditActors.User, default)).Value);
        var resumed = Assert.IsType<RepositorySource>(
            (await Lifecycle.ResumeAsync(Activity(paused), TestAuditActors.User, default)).Value);
        Assert.Equal(GitSourceActivity.Active, resumed.Activity);
        Assert.Equal(3, resumed.Revision);
        var state = await Sources.StateAsync(source.TenantId, source.Id, default);
        Assert.Equal(2, state.RequestedGeneration);
        Assert.Equal(1, state.CompletedGeneration);
        Assert.Null(state.Pending.RetryOfRunId);
        Assert.Equal(new GitRunInitiator(GitRunTrigger.Manual, Data.UserId), state.Pending.Initiator);
        var claim = Assert.IsType<GitWorkClaim>(
            (await Runs.ClaimAsync(
                new GitSourceIdentity(source.TenantId, source.Id),
                "resumed-worker",
                default)).Value);
        Assert.IsType<GitInputUnresolved>(claim.Run.Input);
        Assert.Equal(3, claim.Run.Stamp.ConfigurationRevision);
        Assert.Equal(2, await WakeCount());
        Assert.IsType<GitSourceInactive>(
            (await Lifecycle.ResumeAsync(Activity(resumed), TestAuditActors.User, default)).Value);
    }

    [Fact]
    public async Task Resume_outbox_failure_rolls_back_source_state_and_generation()
    {
        var source = await Create();
        var paused = Assert.IsType<RepositorySource>(
            (await Lifecycle.PauseAsync(Activity(source), TestAuditActors.User, default)).Value);
        var states = Services.GetRequiredService<IMongoCollection<GitSynchronizationState>>();
        var runs = Services.GetRequiredService<IMongoCollection<GitReconciliationRun>>();
        var transactions = Services.GetRequiredService<MongoRunTransaction>();
        var failingSources = new GitRepositorySources(
            Documents,
            states,
            runs,
            Services.GetRequiredService<IMongoCollection<GitSourceRequestReceipt>>(),
            Services.GetRequiredService<RepositoryProviderRegistry>(),
            transactions,
            (
                _, _,
                _) => throw new InvalidOperationException("Injected resume outbox failure"),
            Services.GetRequiredService<AppendTenantAuditRecord>());
        var failing = new GitSourceLifecycleStore(
            Documents,
            states,
            runs,
            Inventory,
            failingSources,
            transactions,
            Services.GetRequiredService<AppendTenantAuditRecord>());
        await Assert.ThrowsAsync<InvalidOperationException>(() => failing.ResumeAsync(
            Activity(paused),
            TestAuditActors.User,
            default));
        var persisted = (await Sources.LoadAsync(source.TenantId, source.Id, default))!;
        Assert.Equal(paused, persisted);
        var state = await Sources.StateAsync(source.TenantId, source.Id, default);
        Assert.Equal(1, state.RequestedGeneration);
        Assert.Equal(1, state.CompletedGeneration);
        Assert.Equal(1, await WakeCount());
    }

    [Fact]
    public async Task Paused_policy_change_keeps_work_stopped_and_exposes_explicit_prune()
    {
        var source = await Create();
        var paused = Assert.IsType<RepositorySource>(
            (await Lifecycle.PauseAsync(Activity(source), TestAuditActors.User, default)).Value);
        var changed = Assert.IsType<RepositorySource>(
            (await Sources.ChangePolicyAsync(
                new ChangeGitSourcePolicy(
                    source.TenantId,
                    source.Id,
                    paused.Revision,
                    new GitSyncPolicy(TimeSpan.FromMinutes(10)),
                    GitPrunePolicy.Prune),
                TestAuditActors.User,
                default)).Value);
        Assert.Equal(GitSourceActivity.Paused, changed.Activity);
        Assert.Equal(GitPrunePolicy.Prune, changed.Prune);
        var state = await Sources.StateAsync(source.TenantId, source.Id, default);
        Assert.Equal(state.RequestedGeneration, state.CompletedGeneration);
        Assert.Equal(1, await WakeCount());
        var view = (await Services.GetRequiredService<GitRepositoryQueries>()
            .SourceAsync(source.TenantId, source.Id, default))!;
        Assert.Equal(GitSourceActivity.Paused, view.Activity);
        Assert.Equal(GitPrunePolicy.Prune, view.Prune);
    }

    [Fact]
    public async Task Ordinary_signals_and_recovery_do_not_schedule_paused_or_detached_sources()
    {
        var source = await Create();
        var paused = Assert.IsType<RepositorySource>(
            (await Lifecycle.PauseAsync(Activity(source), TestAuditActors.User, default)).Value);
        var scheduler = Services.GetRequiredService<GitSourceScheduling>();
        var signal = new RepositorySyncSignal(
            source.TenantId,
            source.Repository.Provider,
            source.Repository.ConnectionId,
            source.Repository.ExternalRepositoryId,
            source.Repository.Branch,
            "push");
        await scheduler.RequestRepositorySyncAsync(signal, default);
        Assert.Empty(await scheduler.RecoverableSourcesAsync(default));
        var detached = paused.BeginDetach().CompleteDetach(0);
        await Documents.ReplaceOneAsync(item => item.Id == source.Id, detached);
        await scheduler.RequestRepositorySyncAsync(signal with { SignalId = "later-push" }, default);
        Assert.Empty(await scheduler.RecoverableSourcesAsync(default));
        Assert.Equal(1, (await Sources.StateAsync(source.TenantId, source.Id, default)).RequestedGeneration);
        Assert.Equal(1, await WakeCount());
    }

    [Fact]
    public async Task Paused_poll_candidates_do_not_starve_later_active_sources()
    {
        var inactive = await Create();
        await Lifecycle.PauseAsync(Activity(inactive), TestAuditActors.User, default);
        var active = await Create();
        var states = Services.GetRequiredService<IMongoCollection<GitSynchronizationState>>();
        await states.UpdateOneAsync(
            item => item.Source.SourceId == inactive.Id,
            Builders<GitSynchronizationState>.Update.Set(item => item.NextPollAtUtc, DateTime.UtcNow.AddDays(-1)));
        var current = await Sources.StateAsync(active.TenantId, active.Id, default);
        await states.ReplaceOneAsync(
            item => item.Id == current.Id,
            current with
            {
                CompletedGeneration = current.RequestedGeneration,
                NextPollAtUtc = DateTime.UtcNow.AddMinutes(-1),
            });
        var options = Options.Create(
            new GitOpsWorkerOptions
            {
                BatchSize = 1,
            });
        var scheduler = new GitSourceScheduling(
            Documents,
            states,
            Services.GetRequiredService<IMongoCollection<GitReconciliationRun>>(),
            Services.GetRequiredService<IMongoCollection<GitSourceRequestReceipt>>(),
            Inventory,
            Services.GetRequiredService<IMongoCollection<GitAcceptedReference>>(),
            Services.GetRequiredService<MongoRunTransaction>(),
            Services.GetRequiredService<StoreOutboxWrites>(),
            TimeProvider.System,
            options);
        Assert.Equal(
            new GitSourceIdentity(active.TenantId, active.Id),
            Assert.Single(await scheduler.RecoverableSourcesAsync(default)));
        Assert.Equal(1, (await Sources.StateAsync(inactive.TenantId, inactive.Id, default)).RequestedGeneration);
    }

    [Fact]
    public async Task Delete_requires_empty_inventory_including_pending_removal_and_no_pending_work()
    {
        var source = await Create();
        Assert.IsType<GitSourceBusy>(
            (await Lifecycle.DeleteAsync(
                new DeleteGitSource(source.TenantId, source.Id, source.Revision),
                TestAuditActors.User,
                default)).Value);
        var paused = Assert.IsType<RepositorySource>(
            (await Lifecycle.PauseAsync(Activity(source), TestAuditActors.User, default)).Value);
        await Inventory.InsertOneAsync(Ownership(source) with { PendingRemoval = true });
        var blocked = Assert.IsType<GitSourceDetachRequired>(
            (await Lifecycle.DeleteAsync(
                new DeleteGitSource(source.TenantId, source.Id, paused.Revision),
                TestAuditActors.User,
                default)).Value);
        Assert.Equal(1, blocked.OwnedResources);
        var retained = (await Sources.LoadAsync(source.TenantId, source.Id, default))!;
        Assert.Equal(GitSourceActivity.Paused, retained.Activity);
    }

    [Fact]
    public async Task Tombstone_hides_source_and_history_but_preserves_creation_idempotency()
    {
        var request = Creation();
        var source = Assert.IsType<RepositorySource>(
            (await Sources.CreateAsync(request, TestAuditActors.User, default)).Value);
        var claim = Assert.IsType<GitWorkClaim>(
            (await Runs.ClaimAsync(new GitSourceIdentity(source.TenantId, source.Id), "worker", default)).Value);
        var paused = Assert.IsType<RepositorySource>(
            (await Lifecycle.PauseAsync(Activity(source), TestAuditActors.User, default)).Value);
        var deletion = new DeleteGitSource(source.TenantId, source.Id, paused.Revision);
        Assert.IsType<GitSourceDeletionRecorded>(
            (await Lifecycle.DeleteAsync(deletion, TestAuditActors.User, default)).Value);
        Assert.IsType<GitSourceDeletionRecorded>(
            (await Lifecycle.DeleteAsync(deletion, TestAuditActors.User, default)).Value);
        Assert.Null(await Sources.LoadAsync(source.TenantId, source.Id, default));
        var queries = Services.GetRequiredService<GitRepositoryQueries>();
        Assert.Null(await queries.SourceAsync(source.TenantId, source.Id, default));
        Assert.Empty((await queries.ListAsync(source.TenantId, 1, 50, default)).Items);
        Assert.Null(await queries.RunsAsync(source.TenantId, source.Id, 1, 50, default));
        Assert.Null(await queries.RunAsync(source.TenantId, source.Id, claim.Run.Id, default));
        Assert.Null(await queries.OperationsAsync(source.TenantId, source.Id, claim.Run.Id, 1, 50, default));
        Assert.IsType<GitSourceCreationDeleted>(
            (await Sources.CreateAsync(request, TestAuditActors.User, default)).Value);
        Assert.IsType<GitSourceNotFound>(
            (await Sources.RequestSyncAsync(Command(paused), TestAuditActors.User, default)).Value);
        var tombstone = await Documents.Find(item => item.Id == source.Id).SingleAsync();
        Assert.Equal(GitSourceActivity.Deleted, tombstone.Activity);
        Assert.Equal(source.Audit.CreatedByUserId, tombstone.Audit.CreatedByUserId);
        Assert.InRange(
            tombstone.Audit.CreatedAtUtc,
            source.Audit.CreatedAtUtc.AddMilliseconds(-1),
            source.Audit.CreatedAtUtc);
        Assert.Equal(1, await Documents.CountDocumentsAsync(_ => true));
        Assert.NotNull(await Sources.RunAsync(source.TenantId, source.Id, claim.Run.Id, default));
    }

    [Fact]
    public async Task Generic_retry_cannot_reuse_consumed_lifecycle_approval_in_a_new_run()
    {
        var source = await Create();
        var claim = Assert.IsType<GitWorkClaim>(
            (await Runs.ClaimAsync(new GitSourceIdentity(source.TenantId, source.Id), "lifecycle-worker", default))
            .Value);
        var now = DateTime.UtcNow;
        var snapshot = new GitAcceptedSnapshot(new string('a', 40), "desired", "gitops.vpole.cloud/v1alpha1", [], []);
        var preview = GitOperationPreviewFactory.Create(
            "preview",
            new GitPreviewSourceStamp(
                new GitSourceIdentity(source.TenantId, source.Id),
                source.Revision,
                0,
                new GitPreviewRepositoryInput(source.Repository, snapshot)),
            new GitPreviewRelocateSource(source.Repository with { ManifestDirectory = "next" }),
            [],
            now);
        preview = preview.Confirm(
            new GitPreviewConfirmationContext(
                preview.Id,
                preview.Revision,
                preview.Source,
                [],
                Data.UserId,
                now,
                claim.Run.Id));
        var finished = claim.Run with
        {
            Input = new GitInputLifecycle(GitLifecycleExecutionPlanFactory.Create(preview)),
            State = new GitRunFinished(GitRunCompletion.Blocked, now),
        };
        Assert.NotNull(finished.Commit);
        await Services.GetRequiredService<IMongoCollection<GitReconciliationRun>>()
            .ReplaceOneAsync(item => item.Id == finished.Id, finished);
        var states = Services.GetRequiredService<IMongoCollection<GitSynchronizationState>>();
        var current = await Sources.StateAsync(source.TenantId, source.Id, default);
        await states.ReplaceOneAsync(
            item => item.Id == current.Id,
            current.CompleteRun(finished.Stamp, GitRunCompletion.Blocked));

        var retried = await Sources.RetryAsync(
            new RetryGitSourceCommand(Command(source), finished.Id),
            TestAuditActors.User,
            default);
        Assert.IsType<GitRetryNotAvailable>(retried.Value);
        Assert.Equal(1, (await Sources.StateAsync(source.TenantId, source.Id, default)).RequestedGeneration);
        Assert.Equal(
            1,
            await Services.GetRequiredService<IMongoCollection<GitReconciliationRun>>().CountDocumentsAsync(_ => true));
    }

    [Fact]
    public async Task Activity_commands_enforce_tenant_and_revision()
    {
        var source = await Create();
        Assert.IsType<GitSourceNotFound>(
            (await Lifecycle.PauseAsync(
                Activity(source) with
                {
                    TenantId = "foreign",
                },
                TestAuditActors.User,
                default)).Value);
        Assert.IsType<GitSourceRevisionConflict>(
            (await Lifecycle.PauseAsync(
                Activity(source) with
                {
                    ExpectedRevision = 99,
                },
                TestAuditActors.User,
                default)).Value);
        Assert.IsType<GitSourceNotFound>(
            (await Lifecycle.DeleteAsync(new DeleteGitSource("foreign", source.Id, 1), TestAuditActors.User, default))
            .Value);
        var unchanged = (await Sources.LoadAsync(source.TenantId, source.Id, default))!;
        Assert.Equal(GitSourceActivity.Active, unchanged.Activity);
    }

    private async Task<RepositorySource> Create() => Assert.IsType<RepositorySource>(
        (await Sources.CreateAsync(Creation(), TestAuditActors.User, default)).Value);

    private CreateGitRepositorySource Creation() => new(
        Data.TenantId,
        Guid.NewGuid().ToString("D"),
        new GitRepositoryLocation("Example", "connection", "repository", "main", ""),
        new GitSyncPolicy(TimeSpan.FromMinutes(5)),
        new GitSourceAudit(Data.UserId, DateTime.UtcNow),
        "https://example.test/repository");

    private ChangeGitSourceActivity Activity(RepositorySource source) => new(
        source.TenantId,
        source.Id,
        source.Revision,
        Data.UserId);

    private GitSourceCommand Command(RepositorySource source) => new(
        source.TenantId,
        source.Id,
        source.Revision,
        Guid.NewGuid().ToString("D"),
        new GitRunInitiator(GitRunTrigger.Manual, Data.UserId));

    private static ManagedDeclaration Ownership(RepositorySource source) => new(
        source.Id + "/ownership",
        source.TenantId,
        "Widget",
        "demo",
        source.Id,
        source.DisplayUrl,
        "resource",
        "desired",
        null,
        null,
        false,
        "run",
        "Prepare",
        0,
        GitResourceMaterialization.Created,
        GitManagedProjectionsFactory.Empty());

    private Task<long> WakeCount() => DbContext.OutboxMessages.CountDocumentsAsync(item =>
        item.EventType == "pole.gitops/v1/source-work-requested");
}
