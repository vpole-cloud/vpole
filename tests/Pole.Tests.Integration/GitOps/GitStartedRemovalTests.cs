// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.GitOps.Application.Endpoints.Sources;
using Pole.Features.GitOps.Application.Lifecycle;
using Pole.Features.GitOps.Application.Runs;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

public sealed partial class GitPrunePlanningTests
{
    private static readonly string NextCommit = new('b', 40);

    private IMongoCollection<GitOperationReceipt> Receipts =>
        Services.GetRequiredService<IMongoCollection<GitOperationReceipt>>();

    [Theory]
    [InlineData(GitPrunePolicy.Retain)]
    [InlineData(GitPrunePolicy.Prune)]
    public async Task A_new_commit_is_applied_while_an_approved_removal_waits_and_the_entry_leaves_after_the_resource(
        GitPrunePolicy policy)
    {
        var (source, approved) = await StartApprovedRemovalAsync(policy);
        repository.Commit = NextCommit;
        repository.Files = [Manifest("Gadget", "kept", value: "next")];

        await SyncAsync(source);

        var superseded = (await Sources.RunAsync(source.TenantId, source.Id, approved.Id, default))!;
        Assert.Equal(GitRunCompletion.Superseded, Assert.IsType<GitRunFinished>(superseded.State).Completion);
        Assert.Empty(superseded.Diagnostics);
        Assert.Equal(RepositoryOperationStatus.PendingCleanup, await RemovalStatusAsync(source, approved));
        await AssertCompletedAsync(source, GitRunCompletion.ConfigurationApplied);
        Assert.Equal("next", (await gadgets.Documents.Find(_ => true).SingleAsync())["Value"].AsString);
        Assert.Equal(1, await widgets.Documents.CountDocumentsAsync(_ => true));
        Assert.Equal(["kept-id", "old-id"], await OwnedIdsAsync());

        // The wait adds no run of its own: every requested synchronization has one run, as without a removal.
        var runs = await Runs.CountDocumentsAsync(_ => true);
        await SyncAsync(source);
        await AssertCompletedAsync(source, GitRunCompletion.AlreadyCurrent);
        Assert.Equal(runs + 1, await Runs.CountDocumentsAsync(_ => true));
        Assert.Equal(["kept-id", "old-id"], await OwnedIdsAsync());

        await widgets.Documents.DeleteOneAsync(_ => true);
        var revision = (await Sources.StateAsync(source.TenantId, source.Id, default)).InventoryRevision;
        await SyncAsync(source);
        await SyncAsync(source);

        await AssertCompletedAsync(source, GitRunCompletion.AlreadyCurrent);
        Assert.Equal(["kept-id"], await OwnedIdsAsync());
        Assert.Equal(revision + 1, (await Sources.StateAsync(source.TenantId, source.Id, default)).InventoryRevision);
        Assert.Equal(1, widgets.RemovalRequests);
        // The completion belongs to the approved operation and not to the commit that noticed it.
        Assert.Equal(approved.Id, (await CompletionsAsync()).Single().RunId);
        Assert.Equal(RepositoryOperationStatus.Succeeded, await RemovalStatusAsync(source, approved));
    }

    [Theory]
    [InlineData(GitPrunePolicy.Prune, "remove")]
    [InlineData(GitPrunePolicy.Prune, "replace")]
    [InlineData(GitPrunePolicy.Prune, "adopt")]
    [InlineData(GitPrunePolicy.Retain, "replace")]
    [InlineData(GitPrunePolicy.Retain, "adopt")]
    public async Task A_new_commit_with_its_own_dangerous_change_still_needs_its_own_approval(
        GitPrunePolicy policy,
        string change)
    {
        var (source, _) = await StartApprovedRemovalAsync(policy);
        if (change == "adopt")
            await Insert(gadgets, source.TenantId, "manual", "manual-id");
        gadgets.Protection = GitLifecycleProtection.ProtectedData;
        repository.Commit = NextCommit;
        repository.Files = change switch
        {
            "remove" => [Manifest("Widget", "other")],
            "replace" => [Manifest("Gadget", "kept", "new-identity")],
            _ => [Manifest("Gadget", "kept"), Manifest("Gadget", "manual")],
        };
        var gadgetsBefore = await GadgetsAsync();

        await SyncAsync(source);

        await AssertCompletedAsync(source, GitRunCompletion.Blocked);
        Assert.Equal(gadgetsBefore, await GadgetsAsync());
        Assert.Superset(new HashSet<string> { "kept-id", "old-id" }, (await OwnedIdsAsync()).ToHashSet());
        Assert.DoesNotContain("manual-id", await OwnedIdsAsync());
        Assert.Equal(1, widgets.RemovalRequests);
        if (change == "adopt")
            Assert.Equal(nameof(DeclarationAdoptionRequired), Assert.Single((await Latest(source)).Diagnostics).Code);
        if (change != "remove")
            return;
        // The plan to approve names only the new removal, not the one that is already running.
        Assert.Equal("kept-id", Assert.Single(await AwaitedRemovalsAsync(source)).ResourceId);

        async Task<IEnumerable<(string, long, string, string)>> GadgetsAsync() =>
            (await gadgets.Documents.Find(_ => true).ToListAsync()).Select(item => (item["_id"].AsString,
                item["Revision"].ToInt64(), item["Identity"].AsString, item["Value"].AsString))
            .Order();
    }

    [Fact]
    public async Task A_head_that_returns_to_the_approved_commit_starts_no_second_removal()
    {
        var (source, approved) = await StartApprovedRemovalAsync(GitPrunePolicy.Prune);
        repository.Commit = NextCommit;
        await MakeCheckDueAsync(source);
        await Worker.ProcessAsync(new GitSourceIdentity(source.TenantId, source.Id), default);
        repository.Commit = approved.Commit!;

        await SyncAsync(source);

        await AssertCompletedAsync(source, GitRunCompletion.AlreadyCurrent);
        Assert.Equal(approved.Commit, (await Latest(source)).Commit);
        Assert.Equal(1, widgets.RemovalRequests);
        Assert.Equal(["kept-id", "old-id"], await OwnedIdsAsync());
    }

    [Theory]
    [InlineData("source")]
    [InlineData("tenant")]
    [InlineData("resource")]
    [InlineData("missing")]
    public async Task An_absent_resource_without_its_own_started_removal_keeps_its_entry(string receipt)
    {
        var (source, _) = await StartApprovedRemovalAsync(GitPrunePolicy.Retain);
        var begun = await Receipts.Find(item => item.Lifecycle!.Step == GitLifecycleStep.BeginRemoval).SingleAsync();
        await Receipts.DeleteOneAsync(item => item.Id == begun.Id);
        if (receipt != "missing")
            await Receipts.InsertOneAsync(
                receipt switch
                {
                    "source" => begun with { SourceId = "other" },
                    "tenant" => begun with { TenantId = "other" },
                    _ => begun with
                    {
                        ResourceId = "earlier-id",
                        Lifecycle = begun.Lifecycle! with
                        {
                            Subject = begun.Lifecycle!.Subject with { ResourceId = "earlier-id" },
                        },
                    },
                });
        await widgets.Documents.DeleteOneAsync(_ => true);
        repository.Commit = NextCommit;

        await SyncAsync(source);

        Assert.Equal(["kept-id", "old-id"], await OwnedIdsAsync());
        Assert.Empty(await CompletionsAsync());
    }

    [Fact]
    public async Task A_resource_that_cannot_be_read_is_not_gone()
    {
        var (source, _) = await StartApprovedRemovalAsync(GitPrunePolicy.Retain);
        repository.Commit = NextCommit;
        await SyncAsync(source);
        await widgets.Documents.DeleteOneAsync(_ => true);
        widgets.LifecycleFailure = new DeclarationPostconditionFailed();

        await SyncAsync(source);

        Assert.Equal(["kept-id", "old-id"], await OwnedIdsAsync());
        Assert.Empty(await CompletionsAsync());
        widgets.LifecycleFailure = null;
        await SyncAsync(source);
        Assert.Equal(["kept-id"], await OwnedIdsAsync());
    }

    [Fact]
    public async Task An_interrupted_drop_or_a_server_that_lost_its_run_changes_nothing()
    {
        var (source, _) = await StartApprovedRemovalAsync(GitPrunePolicy.Retain, "second");
        repository.Commit = NextCommit;
        await SyncAsync(source);
        await widgets.Documents.DeleteManyAsync(_ => true);
        var reads = 0;
        widgets.BeforeLifecycleRead = _ =>
        {
            if (++reads == 2)
                throw new InjectedInterruption();
        };

        await Assert.ThrowsAsync<InjectedInterruption>(() => SyncAsync(source));

        Assert.Equal(["kept-id", "old-id", "second-id"], await OwnedIdsAsync());
        Assert.Empty(await CompletionsAsync());
        widgets.BeforeLifecycleRead = null;
        var interrupted = await Latest(source);
        await Runs.ReplaceOneAsync(
            item => item.Id == interrupted.Id,
            interrupted with { State = new GitRunDelayed(1, DateTime.UtcNow.AddMinutes(-1)) });
        var claim = Assert.IsType<GitWorkClaim>(
            (await Services.GetRequiredService<GitRunStore>()
                .ClaimAsync(new GitSourceIdentity(source.TenantId, source.Id), "first", default)).Value);
        await Runs.ReplaceOneAsync(
            item => item.Id == claim.Run.Id,
            claim.Run with
            {
                State = new GitRunClaimed(new GitRunLease("second", 3, DateTime.UtcNow.AddMinutes(5))),
            });

        Assert.IsType<StaleGitExecution>(
            (await Services.GetRequiredService<GitPrunePlanning>().PlanAsync(claim, default)).Value);

        Assert.Equal(["kept-id", "old-id", "second-id"], await OwnedIdsAsync());
        Assert.Empty(await CompletionsAsync());
    }

    [Fact]
    public async Task A_parent_that_has_not_started_keeps_its_plan_and_needs_a_new_approval()
    {
        var source = await Create();
        widgets.SlowRemoval = true;
        await Own(source, gadgets, "kept", "kept-id");
        await Own(source, widgets, "parent", "parent-id");
        await Own(source, widgets, "child", "child-id");
        await widgets.Documents.UpdateOneAsync(
            item => item["_id"] == "child-id",
            Builders<BsonDocument>.Update.Set("TargetResourceId", "parent-id"));
        repository.Files = [Manifest("Gadget", "kept")];
        await ConfirmChanges(source, new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Remove));
        await Worker.ProcessAsync(new GitSourceIdentity(source.TenantId, source.Id), default);
        Assert.Equal(1, widgets.RemovalRequests);
        repository.Commit = NextCommit;
        await MakeCheckDueAsync(source);

        await Worker.ProcessAsync(new GitSourceIdentity(source.TenantId, source.Id), default);

        var stopped = await Latest(source);
        Assert.Equal(GitRunCompletion.Blocked, Assert.IsType<GitRunFinished>(stopped.State).Completion);
        Assert.Equal(nameof(GitLifecycleApprovalStale), Assert.Single(stopped.Diagnostics).Code);
        await SyncAsync(source);
        // The parent waits for the child, so the new plan keeps both and their order.
        Assert.Equal(["child-id", "parent-id"], await AwaitedIdsAsync());

        await widgets.Documents.DeleteOneAsync(item => item["_id"] == "child-id");
        await SyncAsync(source);

        Assert.Equal(["kept-id", "parent-id"], await OwnedIdsAsync());
        Assert.Equal(["parent-id"], await AwaitedIdsAsync());
        Assert.Equal(1, widgets.RemovalRequests);
        Assert.False((await widgets.Documents.Find(_ => true).SingleAsync()).GetValue("Deleting", false).AsBoolean);

        async Task<IEnumerable<string>> AwaitedIdsAsync() =>
            (await AwaitedRemovalsAsync(source)).Select(item => item.ResourceId).Order();
    }

    /// <summary>Nobody approves a plan of the prune policy, so its run is the only place that checks the names.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_automatic_removal_starts_no_other_one_after_a_name_was_taken(bool taken)
    {
        var source = await Create();
        widgets.SlowRemoval = true;
        await Own(source, widgets, "parent", "parent-id");
        await Own(source, widgets, "child", "child-id");
        await widgets.Documents.UpdateOneAsync(
            item => item["_id"] == "child-id",
            Builders<BsonDocument>.Update.Set("TargetResourceId", "parent-id"));
        repository.Files = [Manifest("Gadget", "new")];
        await Worker.ProcessAsync(new GitSourceIdentity(source.TenantId, source.Id), default);
        Assert.Equal(1, widgets.RemovalRequests);
        if (taken)
            await Insert(gadgets, source.TenantId, "new", "manual-id");
        await widgets.Documents.DeleteOneAsync(item => item["_id"] == "child-id");
        await MakeCheckDueAsync(source);

        await Worker.ProcessAsync(new GitSourceIdentity(source.TenantId, source.Id), default);

        Assert.Equal(taken ? 1 : 2, widgets.RemovalRequests);
        var run = await Latest(source);
        Assert.IsType<GitPreviewPolicyAuthorized>(Assert.IsType<GitInputLifecycle>(run.Input).Plan.Authorization);
        if (taken)
            Assert.Equal(nameof(GitLifecycleApprovalStale), Assert.Single(run.Diagnostics).Code);
        else
            Assert.IsType<GitRunWaitingCleanup>(run.State);
    }

    [Fact]
    public async Task A_restored_resource_needs_a_new_approval()
    {
        var (source, _) = await StartApprovedRemovalAsync(GitPrunePolicy.Prune);
        repository.Commit = NextCommit;
        await SyncAsync(source);
        await widgets.Documents.UpdateOneAsync(
            _ => true,
            Builders<BsonDocument>.Update.Set("Deleting", false).Inc("Revision", 1L));

        await SyncAsync(source);

        Assert.Equal("old-id", Assert.Single(await AwaitedRemovalsAsync(source)).ResourceId);
        Assert.Equal(1, widgets.RemovalRequests);
    }

    [Fact]
    public async Task Pause_and_resume_release_new_commits_from_an_automatic_removal_that_hangs()
    {
        var source = await Create();
        widgets.SlowRemoval = true;
        await Own(source, gadgets, "kept", "kept-id");
        await Own(source, widgets, "old", "old-id");
        repository.Files = [Manifest("Gadget", "kept")];
        await Worker.ProcessAsync(new GitSourceIdentity(source.TenantId, source.Id), default);
        var automatic = await Latest(source);
        repository.Commit = NextCommit;
        repository.Files = [Manifest("Gadget", "kept", value: "next")];
        await SyncAsync(source);
        Assert.Equal(automatic.Id, (await Latest(source)).Id);
        Assert.IsType<GitRunWaitingCleanup>((await Latest(source)).State);

        var resumed = await PauseThenResumeAsync(source);
        await Worker.ProcessAsync(new GitSourceIdentity(source.TenantId, source.Id), default);

        await AssertCompletedAsync(source, GitRunCompletion.ConfigurationApplied);
        Assert.Equal("next", (await gadgets.Documents.Find(_ => true).SingleAsync())["Value"].AsString);
        Assert.Equal(["kept-id", "old-id"], await OwnedIdsAsync());
        await widgets.Documents.DeleteOneAsync(_ => true);
        await SyncAsync(resumed);
        Assert.Equal(["kept-id"], await OwnedIdsAsync());
        Assert.Equal(1, widgets.RemovalRequests);
    }

    [Theory]
    [InlineData(GitPrunePolicy.Retain)]
    [InlineData(GitPrunePolicy.Prune)]
    public async Task An_entry_that_a_blocked_run_left_behind_is_dropped_without_a_new_approval(GitPrunePolicy policy)
    {
        var (source, approved) = await StartApprovedRemovalAsync(policy);
        // Earlier versions ended the waiting run as blocked when a new commit arrived.
        await Runs.ReplaceOneAsync(
            item => item.Id == approved.Id,
            approved with
            {
                State = new GitRunFinished(GitRunCompletion.Blocked, DateTime.UtcNow),
                Diagnostics = [new GitRunDiagnostic(nameof(GitLifecycleApprovalStale), null, null, null, null)],
            });
        var state = await Sources.StateAsync(source.TenantId, source.Id, default);
        await Services.GetRequiredService<IMongoCollection<GitSynchronizationState>>()
            .ReplaceOneAsync(item => item.Id == state.Id, state.CompleteRun(approved.Stamp, GitRunCompletion.Blocked));
        await widgets.Documents.DeleteOneAsync(_ => true);
        repository.Commit = NextCommit;
        repository.Files = [Manifest("Gadget", "kept", value: "next")];

        await SyncAsync(source);

        await AssertCompletedAsync(source, GitRunCompletion.ConfigurationApplied);
        Assert.Equal(["kept-id"], await OwnedIdsAsync());
        Assert.Equal("next", (await gadgets.Documents.Find(_ => true).SingleAsync())["Value"].AsString);
    }

    [Theory]
    [InlineData(GitPrunePolicy.Retain)]
    [InlineData(GitPrunePolicy.Prune)]
    public async Task A_returned_declaration_holds_its_whole_commit_and_then_gets_a_new_resource(GitPrunePolicy policy)
    {
        var (source, approved) = await StartApprovedRemovalAsync(policy);
        repository.Commit = NextCommit;
        repository.Files = [Manifest("Gadget", "kept", value: "next"), Manifest("Widget", "old")];

        for (var poll = 0; poll < 2; poll++)
        {
            await SyncAsync(source);

            var blocked = await Latest(source);
            Assert.Equal(GitRunCompletion.Blocked, Assert.IsType<GitRunFinished>(blocked.State).Completion);
            Assert.Equal(nameof(DeclarationIdentityChanged), Assert.Single(blocked.Diagnostics).Code);
            Assert.Equal("value", (await gadgets.Documents.Find(_ => true).SingleAsync())["Value"].AsString);
            Assert.Equal(["kept-id", "old-id"], await OwnedIdsAsync());
        }

        await widgets.Documents.DeleteOneAsync(_ => true);
        await SyncAsync(source);

        await AssertReturnedAsync(source);
        Assert.Equal(approved.Id, (await CompletionsAsync()).Single().RunId);
        await SyncAsync(source);
        await AssertCompletedAsync(source, GitRunCompletion.AlreadyCurrent);
    }

    [Fact]
    public async Task A_declaration_that_returns_after_the_resource_is_gone_gets_a_new_resource_at_once()
    {
        var (source, _) = await StartApprovedRemovalAsync(GitPrunePolicy.Retain);
        await widgets.Documents.DeleteOneAsync(_ => true);
        repository.Commit = NextCommit;
        repository.Files = [Manifest("Gadget", "kept", value: "next"), Manifest("Widget", "old")];

        await SyncAsync(source);

        await AssertReturnedAsync(source);
    }

    [Fact]
    public async Task A_retry_of_the_blocked_commit_never_recreates_the_removed_resource_ID()
    {
        var (source, _) = await StartApprovedRemovalAsync(GitPrunePolicy.Retain);
        repository.Commit = NextCommit;
        repository.Files = [Manifest("Gadget", "kept", value: "next"), Manifest("Widget", "old")];
        await SyncAsync(source);
        await widgets.Documents.DeleteOneAsync(_ => true);

        // A retry keeps the accepted snapshot, and with it the ID of the removed resource.
        Assert.IsType<GitSourceScheduled>(
            (await Sources.RetryAsync(
                new RetryGitSourceCommand(
                    new GitSourceCommand(
                        source.TenantId,
                        source.Id,
                        source.Revision,
                        "retry",
                        new GitRunInitiator(GitRunTrigger.Manual, Data.UserId)),
                    (await Latest(source)).Id),
                TestAuditActors.User,
                default)).Value);
        await Worker.ProcessAsync(new GitSourceIdentity(source.TenantId, source.Id), default);

        await AssertCompletedAsync(source, GitRunCompletion.Blocked);
        Assert.Equal("value", (await gadgets.Documents.Find(_ => true).SingleAsync())["Value"].AsString);
        Assert.Equal(0, await widgets.Documents.CountDocumentsAsync(_ => true));
        await SyncAsync(source);
        await AssertReturnedAsync(source);
    }

    private async Task AssertReturnedAsync(RepositorySource source)
    {
        var applied = await Latest(source);
        Assert.IsType<GitInputAccepted>(applied.Input);
        Assert.Equal(GitRunCompletion.ConfigurationApplied, Assert.IsType<GitRunFinished>(applied.State).Completion);
        var created = (await widgets.Documents.Find(_ => true).SingleAsync())["_id"].AsString;
        Assert.NotEqual("old-id", created);
        Assert.Equal(new HashSet<string> { "kept-id", created }, (await OwnedIdsAsync()).ToHashSet());
        Assert.Equal("next", (await gadgets.Documents.Find(_ => true).SingleAsync())["Value"].AsString);
        Assert.Equal(1, widgets.RemovalRequests);
    }

    /// <summary>Confirms the removal of protected widgets and leaves the run waiting for their slow deletion.</summary>
    private async Task<(RepositorySource Source, GitReconciliationRun Run)> StartApprovedRemovalAsync(
        GitPrunePolicy policy,
        params string[] others)
    {
        var source = await Create(policy);
        widgets.SlowRemoval = true;
        widgets.Protection = GitLifecycleProtection.ProtectedData;
        await Own(source, gadgets, "kept", "kept-id");
        foreach (var name in others.Prepend("old"))
            await Own(source, widgets, name, $"{name}-id");
        repository.Files = [Manifest("Gadget", "kept")];
        await ConfirmChanges(source, new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Remove));
        await Worker.ProcessAsync(new GitSourceIdentity(source.TenantId, source.Id), default);
        var run = await Latest(source);
        Assert.IsType<GitRunWaitingCleanup>(run.State);
        return (source, run);
    }

    /// <summary>Requests a synchronization and works until the source has nothing left to do.</summary>
    private async Task SyncAsync(RepositorySource source)
    {
        await MakeCheckDueAsync(source);
        Assert.IsType<GitSourceScheduled>(
            (await Sources.RequestSyncAsync(
                new GitSourceCommand(
                    source.TenantId,
                    source.Id,
                    source.Revision,
                    Guid.NewGuid().ToString("D"),
                    new GitRunInitiator(GitRunTrigger.Manual, Data.UserId)),
                TestAuditActors.User,
                default)).Value);
        await Worker.ProcessAsync(new GitSourceIdentity(source.TenantId, source.Id), default);
        await Worker.ProcessAsync(new GitSourceIdentity(source.TenantId, source.Id), default);
    }

    private async Task MakeCheckDueAsync(RepositorySource source)
    {
        var run = await Latest(source);
        if (run.State is GitRunWaitingCleanup waiting)
            await Runs.ReplaceOneAsync(
                item => item.Id == run.Id,
                run with { State = waiting with { NextAttemptAtUtc = DateTime.UtcNow.AddMinutes(-1) } });
    }

    private async Task AssertCompletedAsync(RepositorySource source, GitRunCompletion completion) => Assert.Equal(
        completion,
        Assert.IsType<GitRunFinished>((await Latest(source)).State).Completion);

    private async Task<IReadOnlyList<string>> OwnedIdsAsync() => await Inventory.Find(_ => true)
        .SortBy(item => item.ResourceId)
        .Project(item => item.ResourceId)
        .ToListAsync();

    private Task<List<GitOperationReceipt>> CompletionsAsync() => Receipts
        .Find(item => item.Lifecycle!.Step == GitLifecycleStep.RemovalCompleted)
        .ToListAsync();

    private async Task<IReadOnlyList<GitResourceIdentity>> AwaitedRemovalsAsync(RepositorySource source)
    {
        var awaiting = Assert.IsType<GitInputAwaitingApproval>((await Latest(source)).Input);
        var preview = await Services.GetRequiredService<IMongoCollection<GitOperationPreview>>()
            .Find(item => item.Id == awaiting.PreviewId)
            .SingleAsync();
        return preview.Operations
            .Where(item => item.Action == GitLifecycleAction.Remove)
            .Select(item => item.Resource)
            .ToArray();
    }

    private async Task<RepositoryOperationStatus>
        RemovalStatusAsync(RepositorySource source, GitReconciliationRun run) =>
        (await Services.GetRequiredService<GitRepositoryQueries>()
            .OperationsAsync(source.TenantId, source.Id, run.Id, 1, 100, default))!.Items
        .Single(item => item.Lifecycle is not null)
        .Status;
}
