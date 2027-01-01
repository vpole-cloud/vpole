// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.GitOps.Application.Lifecycle;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.WebServices.Application.Lifecycle;
using Pole.Features.WebServices.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>
///     Each plan reserves another ID for the default scope of a group that it creates. A plan that stopped before it created
///     the group must not keep the next one from being approved.
/// </summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed class GitStoppedPlanTests(
    MongoReplicaSetFixture fixture
) : DeclarativePipelineTestBase(fixture)
{
    private GitRepositorySources Sources => Services.GetRequiredService<GitRepositorySources>();
    private static GitPreviewResourceChanges Intent => new(GitPreviewRemovalDisposition.Remove);
    private static GitPreviewResourceChanges Keep => new(GitPreviewRemovalDisposition.Retain);

    /// <param name="removed">The plan stopped when the service was gone already.</param>
    /// <param name="leftover">Earlier versions also stored the default scope of the new group for the group that exists.</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_plan_with_a_new_group_can_be_approved_again_after_it_stopped(bool removed, bool leftover)
    {
        var old = await StopAsync(removed);
        var references = Services.GetRequiredService<IMongoCollection<GitAcceptedReference>>();
        var demo = await DbContext.ResourceGroups
            .Find(item => item.TenantId == Data.TenantId && item.Name == "demo")
            .SingleAsync();
        Assert.DoesNotContain(
            await references.Find(item => item.ConsumerResourceId == demo.Id).ToListAsync(),
            item => item.Target.Name == "target");
        if (leftover)
        {
            var stored = await references.Find(item => item.Source.TenantId == Data.TenantId &&
                    item.Target.Kind == "DefaultIsolationScope" && item.Target.Name == "target")
                .FirstAsync();
            await references.InsertOneAsync(
                stored with
                {
                    Id = stored.Id.Replace(stored.ConsumerResourceId, demo.Id, StringComparison.Ordinal),
                    ConsumerResourceId = demo.Id,
                });
        }

        var run = await ConfirmLifecycleAsync(Moved(), "again", Keep);
        if (!removed)
        {
            Assert.True(run.State is GitRunWaitingCleanup, Describe(run));
            await FinishRemovalAsync(old);
            run = await ContinueAsync(run);
        }

        await AssertRecreatedAsync(run, old);
    }

    [Fact]
    public async Task The_branch_can_go_back_after_a_plan_stopped_between_its_removals()
    {
        var old = await StopAsync(true);
        // The run finds that the service is gone, and waits for the approval of its plan.
        Assert.Equal(RepositoryPipelineStatus.Blocked, (await Apply(Original(), commit: "back")).Status);

        await AssertRecreatedAsync(await ConfirmLifecycleAsync(Original(), "back", Intent), old);
    }

    /// <summary>
    ///     A refused run stores the default scope of the group that somebody made by hand. Then the group is gone, and nothing
    ///     uses what the run stored.
    /// </summary>
    [Fact]
    public async Task A_plan_with_a_new_group_can_be_approved_after_an_ordinary_run_was_refused()
    {
        await Fixture.PrepareNamedCatalogAsync();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(Original())).Status);
        var service = await WebServices.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        var group = await MakeTargetAsync();
        Assert.Equal(
            RepositoryPipelineStatus.Blocked,
            (await Apply([.. Original(), Group("target")], commit: "refused")).Status);
        await DbContext.ResourceGroups.DeleteOneAsync(item => item.Id == group);

        var run = await ConfirmLifecycleAsync(Moved(), "again", Keep);

        Assert.True(run.State is GitRunWaitingCleanup, Describe(run));
        await FinishRemovalAsync(service);
        await AssertRecreatedAsync(await ContinueAsync(run), service);
    }

    /// <summary>The second plan adopts the group that somebody made by hand, and stops. Then the group is gone.</summary>
    [Fact]
    public async Task A_plan_with_a_new_group_can_be_approved_after_an_adoption_stopped()
    {
        await Fixture.PrepareNamedCatalogAsync();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(Original())).Status);
        var service = await WebServices.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        var run = await ConfirmLifecycleAsync(Moved(), "moved", Intent);
        var group = await MakeTargetAsync();
        await FinishRemovalAsync(service);
        run = await ContinueAsync(run);
        Assert.True(run.State is GitRunFinished { Completion: GitRunCompletion.Blocked }, Describe(run));
        await ApproveAsync("adopted", Keep);
        await PauseAndResumeAsync();
        await DbContext.ResourceGroups.DeleteOneAsync(item => item.Id == group);

        await AssertRecreatedAsync(await ConfirmLifecycleAsync(Moved(), "again", Keep), service);
    }

    [Fact]
    public async Task An_approval_does_not_replace_the_reference_of_a_resource_that_exists()
    {
        await Fixture.PrepareNamedCatalogAsync();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(Original())).Status);
        var demo = await DbContext.ResourceGroups.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        var references = Services.GetRequiredService<IMongoCollection<GitAcceptedReference>>();
        var stored = await references.Find(item => item.ConsumerResourceId == demo.Id).SingleAsync();
        Assert.Equal(demo.DefaultIsolationScopeId, stored.Target.ResourceId);
        stored = stored with { Target = stored.Target with { ResourceId = ObjectId.GenerateNewId().ToString() } };
        await references.ReplaceOneAsync(item => item.Id == stored.Id, stored);
        var plan = Assert.IsType<GitOperationPreview>(await PlanAsync(Intent, Moved(), "moved"));

        Assert.IsType<GitPreviewStale>(await ConfirmAsync(plan));

        Assert.Equal(stored, await references.Find(item => item.Id == stored.Id).SingleAsync());
    }

    private async Task AssertRecreatedAsync(GitReconciliationRun run, WebService old)
    {
        Assert.True(run.State is GitRunFinished { Completion: GitRunCompletion.ConfigurationApplied }, Describe(run));
        var created = await WebServices.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        Assert.NotEqual(old.Id, created.Id);
    }

    private async Task ApproveAsync(string commit, GitPreviewIntent intent)
    {
        var plan = Assert.IsType<GitOperationPreview>(await PlanAsync(intent, Moved(), commit));
        Assert.IsType<GitLifecycleScheduled>(await ConfirmAsync(plan));
    }

    private async Task<object?> ConfirmAsync(GitOperationPreview plan) => (await Services
        .GetRequiredService<GitLifecyclePreviews>()
        .ConfirmAsync(
            new ConfirmLifecyclePreview(
                new GitSourceIdentity(Data.TenantId, source),
                plan.Id,
                plan.Revision,
                Data.UserId),
            TestAuditActors.User,
            default)).Value;

    /// <summary>Somebody makes the new group by hand.</summary>
    private async Task<string> MakeTargetAsync()
    {
        var group = await DbContext.ResourceGroups.Find(item => item.TenantId == Data.TenantId).FirstAsync();
        var id = ObjectId.GenerateNewId().ToString();
        var scope = ObjectId.GenerateNewId().ToString();
        await DbContext.ResourceGroups.InsertOneAsync(
            group with { Id = id, Name = "target", DefaultIsolationScopeId = scope });
        await DbContext.IsolationScopes.InsertOneAsync(
            IsolationScopeFactory.CreateDefault(
                Data.TenantId,
                id,
                IsolationScopeFactory.DefaultOptions with { Id = scope }));
        return id;
    }

    /// <summary>A plan moves the service into a new group. The source is paused before its run, or when the service is gone.</summary>
    private async Task<WebService> StopAsync(bool removed)
    {
        await Fixture.PrepareNamedCatalogAsync();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(Original())).Status);
        var service = await WebServices.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        if (removed)
        {
            var run = await ConfirmLifecycleAsync(Moved(), "moved", Intent);
            Assert.True(run.State is GitRunWaitingCleanup, Describe(run));
            await FinishRemovalAsync(service);
        }
        else
            await ApproveAsync("moved", Intent);

        await PauseAndResumeAsync();
        var stopped = await LatestAsync();
        Assert.True(stopped.State is GitRunFinished { Completion: GitRunCompletion.Superseded }, Describe(stopped));
        return service;
    }

    private async Task FinishRemovalAsync(WebService service)
    {
        await ConfirmPlacementRemovalAsync(service.Id);
        await Services.GetRequiredService<FinalizeWebServiceDeletion>()(Data.TenantId, service.Id);
    }

    private ManifestFile[] Original() => [Group("demo"), Scope("place"), Service("demo", "place")];
    private ManifestFile[] Moved() => [Group("demo"), Group("target"), Service("target", null)];

    private async Task<GitReconciliationRun> LatestAsync()
    {
        var state = (await Sources.StateAsync(Data.TenantId, source, default))!;
        return (await Sources.RunAsync(Data.TenantId, source, state.LatestRunId!, default))!;
    }

    private async Task PauseAndResumeAsync()
    {
        var store = Services.GetRequiredService<GitSourceLifecycleStore>();
        foreach (var pause in new[] { true, false })
        {
            var current = (await Sources.LoadAsync(Data.TenantId, source, default))!;
            var request = new ChangeGitSourceActivity(Data.TenantId, source, current.Revision, Data.UserId);
            _ = pause
                ? await store.PauseAsync(request, TestAuditActors.User, default)
                : await store.ResumeAsync(request, TestAuditActors.User, default);
        }

        Assert.Equal(GitSourceActivity.Active, (await Sources.LoadAsync(Data.TenantId, source, default))!.Activity);
    }

    private static ManifestFile Group(string name) => new(
        $"group-{name}.yaml",
        $$"""
          apiVersion: gitops.vpole.cloud/v1alpha1
          kind: ResourceGroup
          metadata: { name: {{name}} }
          spec: {}
          """);

    private static ManifestFile Scope(string name) => new(
        $"scope-{name}.yaml",
        $$"""
          apiVersion: gitops.vpole.cloud/v1alpha1
          kind: IsolationScope
          metadata: { name: {{name}} }
          spec: { resourceGroup: demo }
          """);

    private ManifestFile Service(string group, string? scope) => AdoptionManifest(
            "WebService",
            [
                .. StageFiveWebSnapshot(spec =>
                {
                    spec["resourceGroup"] = group;
                    if (scope is not null)
                        spec["placement"]!["isolationScope"] = scope;
                }),
                Group("target"),
                Scope("place"),
            ]) with
        {
            Path = "service.yaml",
        };
}
