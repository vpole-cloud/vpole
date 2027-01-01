// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.GitOps.Application.Lifecycle;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_plan_with_a_new_group_can_be_approved_again_after_it_stopped(bool removed)
    {
        var old = await StopAsync(removed);

        var run = await ConfirmLifecycleAsync(
            Moved(),
            "again",
            new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Retain));
        if (!removed)
        {
            Assert.True(run.State is GitRunWaitingCleanup, Describe(run));
            await FinishRemovalAsync(old);
            run = await ContinueAsync(run);
        }

        Assert.True(run.State is GitRunFinished { Completion: GitRunCompletion.ConfigurationApplied }, Describe(run));
        var created = await WebServices.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        Assert.NotEqual(old.Id, created.Id);
    }

    [Fact]
    public async Task The_branch_can_go_back_after_a_plan_stopped_between_its_removals()
    {
        var old = await StopAsync(true);
        // The run finds that the service is gone, and waits for the approval of its plan.
        Assert.Equal(RepositoryPipelineStatus.Blocked, (await Apply(Original(), commit: "back")).Status);

        var run = await ConfirmLifecycleAsync(Original(), "back", Intent);

        Assert.True(run.State is GitRunFinished { Completion: GitRunCompletion.ConfigurationApplied }, Describe(run));
        var created = await WebServices.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        Assert.NotEqual(old.Id, created.Id);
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
        {
            var plan = Assert.IsType<GitOperationPreview>(await PlanAsync(Intent, Moved(), "moved"));
            Assert.IsType<GitLifecycleScheduled>(
                (await Services.GetRequiredService<GitLifecyclePreviews>()
                    .ConfirmAsync(
                        new ConfirmLifecyclePreview(
                            new GitSourceIdentity(Data.TenantId, source),
                            plan.Id,
                            plan.Revision,
                            Data.UserId),
                        TestAuditActors.User,
                        default)).Value);
        }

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
