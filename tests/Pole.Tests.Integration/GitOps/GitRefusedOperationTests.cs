// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Microsoft.Extensions.DependencyInjection;
using Pole.Features.GitOps.Application.Jobs;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

public sealed partial class GitPrunePlanningTests
{
    /// <summary>A refused creation records its resource in the inventory. The rest of the run must not see a foreign change.</summary>
    [Theory]
    [InlineData("first", false, false)]
    [InlineData("first", false, true)]
    [InlineData("second", false, false)]
    [InlineData("first", true, false)]
    public async Task A_run_ends_with_the_reason_when_its_plan_has_a_refused_resource(
        string refused,
        bool exists,
        bool policy)
    {
        var source = await StartRefusedAsync(refused, exists, policy);

        await Worker.ProcessAsync(new GitSourceIdentity(source.TenantId, source.Id), default);

        await AssertRefusedAsync(source, exists ? 2 : 1);
    }

    [Fact]
    public async Task A_new_commit_goes_on_after_a_run_with_a_refused_resource()
    {
        var source = await StartRefusedAsync("first", false, true);
        var identity = new GitSourceIdentity(source.TenantId, source.Id);
        await Worker.ProcessAsync(identity, default);
        gadgets.Refused = null;
        repository.Commit = new string('b', 40);
        await Sources.RequestSyncAsync(
            new GitSourceCommand(
                source.TenantId,
                source.Id,
                source.Revision,
                "next",
                new GitRunInitiator(GitRunTrigger.Manual, Data.UserId)),
            TestAuditActors.User,
            default);

        await Worker.ProcessAsync(identity, default);

        var run = await Latest(source);
        Assert.Equal(repository.Commit, run.Commit);
        Assert.Equal(GitRunCompletion.ConfigurationApplied, Assert.IsType<GitRunFinished>(run.State).Completion);
        Assert.Equal(2, await gadgets.Documents.CountDocumentsAsync(_ => true));
    }

    /// <summary>The recorded revision belongs to the refusal. It does not cover what somebody else changes later.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_interrupted_run_goes_on_after_a_refusal_unless_somebody_changed_the_inventory(bool changed)
    {
        var source = await StartRefusedAsync("first", false, false);
        var identity = new GitSourceIdentity(source.TenantId, source.Id);
        gadgets.BeforeApply = operation => operation.Declaration.Address.Name == "second"
            ? throw new InjectedInterruption()
            : Task.CompletedTask;
        await Assert.ThrowsAsync<InjectedInterruption>(() => Worker.ProcessAsync(identity, default));
        gadgets.BeforeApply = null;
        var delayed = Assert.IsType<GitRunDelayed>((await Latest(source)).State);
        await Runs.UpdateOneAsync(
            _ => true,
            Builders<GitReconciliationRun>.Update.Set(
                item => item.State,
                delayed with { NextAttemptAtUtc = DateTime.UtcNow.AddMinutes(-1) }));
        if (changed)
            await Services.GetRequiredService<IMongoCollection<GitSynchronizationState>>()
                .UpdateOneAsync(
                    _ => true,
                    Builders<GitSynchronizationState>.Update.Inc(item => item.InventoryRevision, 1));

        var report = await Worker.ProcessAsync(identity, default);

        if (!changed)
        {
            await AssertRefusedAsync(source, 1);
            return;
        }

        Assert.Equal(RepositoryExecutionDisposition.LeaseLost, report.Disposition);
        Assert.Equal(0, await gadgets.Documents.CountDocumentsAsync(_ => true));
    }

    /// <summary>The plan keeps or removes the widget, and then applies two gadgets that do not need each other.</summary>
    private async Task<RepositorySource> StartRefusedAsync(
        string refused,
        bool exists,
        bool policy)
    {
        var source = await Create(policy ? GitPrunePolicy.Prune : GitPrunePolicy.Retain);
        await Own(source, widgets, "old", "old-id");
        if (exists)
            await Own(source, gadgets, "first", "first-id");
        gadgets.Refused = refused;
        repository.Files = [Manifest("Gadget", "first", value: "changed"), Manifest("Gadget", "second")];
        if (!policy)
            await ConfirmChanges(source, new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Retain));
        return source;
    }

    private async Task AssertRefusedAsync(RepositorySource source, int gadgetCount)
    {
        var run = await Latest(source);
        Assert.IsType<GitInputLifecycle>(run.Input);
        Assert.Equal(GitRunCompletion.Blocked, Assert.IsType<GitRunFinished>(run.State).Completion);
        Assert.Equal(nameof(DeclarationPostconditionFailed), Assert.Single(run.Diagnostics).Code);
        // The other gadget does not depend on the refused one, so it is applied as in an ordinary run.
        Assert.Equal(gadgetCount, await gadgets.Documents.CountDocumentsAsync(_ => true));
    }
}
