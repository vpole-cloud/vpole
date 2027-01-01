// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.GitOps.Application.Jobs;
using Pole.Features.GitOps.Application.Lifecycle;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.WebServices.Application.Lifecycle;
using Pole.Features.WebServices.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>
///     A plan can delete a resource and then fail, because something that it wants to create exists already. These tests go
///     through what a declared group, scope or resource can be when a plan is made. An accepted plan never creates a name
///     that a resource keeps.
/// </summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed class GitExistingPlacementTests(
    MongoReplicaSetFixture fixture
) : DeclarativePipelineTestBase(fixture)
{
    private const string Target = "target";
    private const string AdoptTarget = "refused: DeclarationAdoptionRequired, target";
    private const string OtherSource = "refused: GitDeclarationOwnershipConflict, target";

    public enum Existing
    {
        Absent,
        ByHand,
        Owned,
        OtherSource,

        /// <summary>A refused creation left an entry of this source, and nothing exists.</summary>
        Reserved,

        /// <summary>The same entry, and somebody made the resource by hand.</summary>
        ReservedByHand,

        /// <summary>A refused creation left an entry of another source, and nothing exists.</summary>
        ReservedByOther,

        /// <summary>The same entry, and somebody made the resource by hand.</summary>
        ReservedByOtherByHand,

        /// <summary>This source created it, and it does not exist any more.</summary>
        Gone,

        /// <summary>The plan replaces it too.</summary>
        Replaced,

        /// <summary>It is being deleted, has no source and still has its name.</summary>
        Deleted,
    }

    /// <summary>What somebody does with a name after the plan was made.</summary>
    public enum Taken
    {
        ByHand,
        ByHandAndDeleted,
        ByAnotherSource,
        ReservedByAnotherSource,
    }

    public enum PlanTask
    {
        Adopt,
        Remove,
        Replace,
        Relocate,
        Apply,
    }

    /// <summary>
    ///     The web service moves into the target, or the target is a Redis beside it. The expected text has the actions for the
    ///     target and for the service. A plan of the tasks Adopt and Remove is for a group that has nothing to do with them.
    /// </summary>
    [Theory]
    [InlineData("IsolationScope", Existing.Absent, PlanTask.Replace, "Apply, Replace")]
    [InlineData("IsolationScope", Existing.Absent, PlanTask.Apply, "Apply, Replace")]
    [InlineData("IsolationScope", Existing.ByHand, PlanTask.Replace, AdoptTarget)]
    [InlineData("IsolationScope", Existing.ByHand, PlanTask.Apply, "Adopt, Replace")]
    [InlineData("IsolationScope", Existing.ByHand, PlanTask.Relocate, "Adopt, Replace")]
    [InlineData("IsolationScope", Existing.ByHand, PlanTask.Adopt, AdoptTarget)]
    [InlineData("IsolationScope", Existing.ByHand, PlanTask.Remove, AdoptTarget)]
    [InlineData("IsolationScope", Existing.Owned, PlanTask.Replace, "Apply, Replace")]
    [InlineData("IsolationScope", Existing.Owned, PlanTask.Apply, "Apply, Replace")]
    [InlineData("IsolationScope", Existing.OtherSource, PlanTask.Replace, OtherSource)]
    [InlineData("IsolationScope", Existing.OtherSource, PlanTask.Apply, OtherSource)]
    [InlineData("IsolationScope", Existing.Reserved, PlanTask.Replace, "Apply, Replace")]
    [InlineData("IsolationScope", Existing.Reserved, PlanTask.Apply, "Apply, Replace")]
    [InlineData("IsolationScope", Existing.ReservedByHand, PlanTask.Replace, AdoptTarget)]
    [InlineData("IsolationScope", Existing.ReservedByHand, PlanTask.Apply, "Adopt, Replace")]
    [InlineData("IsolationScope", Existing.ReservedByHand, PlanTask.Relocate, "Adopt, Replace")]
    [InlineData("IsolationScope", Existing.ReservedByHand, PlanTask.Adopt, AdoptTarget)]
    [InlineData("IsolationScope", Existing.ReservedByHand, PlanTask.Remove, AdoptTarget)]
    [InlineData("IsolationScope", Existing.Replaced, PlanTask.Replace, "Replace, Replace")]
    [InlineData("IsolationScope", Existing.Deleted, PlanTask.Replace, AdoptTarget)]
    [InlineData(
        "IsolationScope",
        Existing.Deleted,
        PlanTask.Apply,
        "refused: DeclarationReferenceUnavailable, demo-api")]
    [InlineData("ResourceGroup", Existing.Absent, PlanTask.Replace, "Apply, Replace")]
    [InlineData("ResourceGroup", Existing.Absent, PlanTask.Apply, "Apply, Replace")]
    [InlineData("ResourceGroup", Existing.ByHand, PlanTask.Replace, AdoptTarget)]
    [InlineData("ResourceGroup", Existing.ByHand, PlanTask.Apply, "Adopt, Replace")]
    [InlineData("ResourceGroup", Existing.Reserved, PlanTask.Replace, "Apply, Replace")]
    [InlineData("ResourceGroup", Existing.Reserved, PlanTask.Apply, "Apply, Replace")]
    [InlineData("ResourceGroup", Existing.ReservedByHand, PlanTask.Replace, AdoptTarget)]
    [InlineData("ResourceGroup", Existing.ReservedByHand, PlanTask.Apply, "Adopt, Replace")]
    [InlineData("ResourceGroup", Existing.Replaced, PlanTask.Replace, "Replace, Replace")]
    [InlineData("ResourceGroup", Existing.Deleted, PlanTask.Replace, AdoptTarget)]
    [InlineData("ResourceGroup", Existing.Deleted, PlanTask.Apply, "refused: WebServiceDeclarationRejected, demo-api")]
    [InlineData("RedisService", Existing.Absent, PlanTask.Replace, "Apply, Replace")]
    [InlineData("RedisService", Existing.ByHand, PlanTask.Replace, AdoptTarget)]
    [InlineData("RedisService", Existing.ByHand, PlanTask.Remove, AdoptTarget)]
    [InlineData("RedisService", Existing.Reserved, PlanTask.Replace, "Apply, Replace")]
    [InlineData("RedisService", Existing.ReservedByHand, PlanTask.Replace, AdoptTarget)]
    [InlineData("RedisService", Existing.ReservedByHand, PlanTask.Apply, "Adopt, Apply")]
    [InlineData("RedisService", Existing.Replaced, PlanTask.Replace, "Replace, Replace")]
    [InlineData("RedisService", Existing.Replaced, PlanTask.Apply, "Replace, Apply")]
    [InlineData("RedisService", Existing.Deleted, PlanTask.Replace, AdoptTarget)]
    [InlineData("RedisService", Existing.Deleted, PlanTask.Apply, "refused: RedisDeclarationRejected, target")]
    [InlineData("IsolationScope", Existing.ReservedByOther, PlanTask.Replace, OtherSource)]
    [InlineData("IsolationScope", Existing.ReservedByOther, PlanTask.Apply, OtherSource)]
    [InlineData("IsolationScope", Existing.ReservedByOther, PlanTask.Relocate, OtherSource)]
    [InlineData("IsolationScope", Existing.ReservedByOther, PlanTask.Adopt, OtherSource)]
    [InlineData("IsolationScope", Existing.ReservedByOther, PlanTask.Remove, OtherSource)]
    [InlineData("IsolationScope", Existing.ReservedByOtherByHand, PlanTask.Replace, OtherSource)]
    [InlineData("IsolationScope", Existing.ReservedByOtherByHand, PlanTask.Apply, OtherSource)]
    [InlineData("IsolationScope", Existing.ReservedByOtherByHand, PlanTask.Relocate, OtherSource)]
    [InlineData("IsolationScope", Existing.ReservedByOtherByHand, PlanTask.Adopt, OtherSource)]
    [InlineData("IsolationScope", Existing.ReservedByOtherByHand, PlanTask.Remove, OtherSource)]
    [InlineData(
        "IsolationScope",
        Existing.Gone,
        PlanTask.Replace,
        "refused: DeclarationManagedResourceMissing, target")]
    [InlineData("IsolationScope", Existing.Gone, PlanTask.Apply, "refused: DeclarationIdentityChanged, target")]
    [InlineData("ResourceGroup", Existing.ReservedByOther, PlanTask.Replace, OtherSource)]
    [InlineData("ResourceGroup", Existing.ReservedByOther, PlanTask.Apply, OtherSource)]
    [InlineData("ResourceGroup", Existing.ReservedByOtherByHand, PlanTask.Replace, OtherSource)]
    [InlineData("ResourceGroup", Existing.ReservedByOtherByHand, PlanTask.Apply, OtherSource)]
    [InlineData("ResourceGroup", Existing.Gone, PlanTask.Replace, "refused: DeclarationManagedResourceMissing, target")]
    [InlineData("ResourceGroup", Existing.Gone, PlanTask.Apply, "refused: DeclarationIdentityChanged, target")]
    [InlineData("RedisService", Existing.ReservedByOther, PlanTask.Replace, OtherSource)]
    [InlineData("RedisService", Existing.ReservedByOther, PlanTask.Apply, OtherSource)]
    [InlineData("RedisService", Existing.ReservedByOtherByHand, PlanTask.Replace, OtherSource)]
    [InlineData("RedisService", Existing.ReservedByOtherByHand, PlanTask.Apply, OtherSource)]
    [InlineData("RedisService", Existing.Gone, PlanTask.Replace, "refused: DeclarationManagedResourceMissing, target")]
    [InlineData("RedisService", Existing.Gone, PlanTask.Apply, "refused: DeclarationIdentityChanged, target")]
    [InlineData("IsolationScope", Existing.Gone, PlanTask.Adopt, "refused: DeclarationManagedResourceMissing, target")]
    [InlineData("IsolationScope", Existing.Gone, PlanTask.Remove, "refused: DeclarationManagedResourceMissing, target")]
    [InlineData("RedisService", Existing.Gone, PlanTask.Adopt, "refused: DeclarationManagedResourceMissing, target")]
    [InlineData("RedisService", Existing.Gone, PlanTask.Remove, "refused: DeclarationManagedResourceMissing, target")]
    public async Task A_plan_knows_what_already_has_a_declared_name(
        string kind,
        Existing existing,
        PlanTask task,
        string expected)
    {
        await Fixture.PrepareNamedCatalogAsync();
        ManifestFile[] unrelated = [Group("demo"), Group("spare"), Group("extra"), Scope("place")];
        var target = kind switch
        {
            "IsolationScope" => Scope(Target),
            "ResourceGroup" => Group(Target),
            _ => Redis("place"),
        };
        var exists = existing is not (Existing.Absent or Existing.Reserved or Existing.ReservedByOther);
        await AssertAppliedAsync([.. unrelated, Service("demo", null), .. exists ? new[] { target } : []]);
        var service = await FindAsync("WebService", "demo-api");
        var spare = await FindAsync("ResourceGroup", "spare");
        var extra = await FindAsync("ResourceGroup", "extra");
        var found = exists ? await FindAsync(kind, Target) : null;
        await PrepareAsync(kind, existing, found);
        if (task == PlanTask.Adopt)
            await ReleaseAsync(extra);
        if (task == PlanTask.Remove)
            unrelated = unrelated.Where(file => file.Path != "group-spare.yaml").ToArray();

        var owner = (await Services.GetRequiredService<GitRepositorySources>()
            .LoadAsync(Data.TenantId, source, default))!;
        var plan = await PlanAsync(
            task switch
            {
                PlanTask.Adopt => new GitPreviewAdoption([extra]),
                PlanTask.Remove => new GitPreviewRemoval([spare]),
                PlanTask.Replace => Replacement(existing == Existing.Replaced ? [service, found!] : [service]),
                PlanTask.Relocate => new GitPreviewRelocateSource(owner.Repository with { Branch = "elsewhere" }),
                _ => new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Remove),
            },
            [
                .. unrelated,
                kind == "RedisService" && existing == Existing.Replaced ? Redis(null) : target,
                kind switch
                {
                    "IsolationScope" => Service("demo", Target),
                    "ResourceGroup" => Service(Target, null),
                    _ => Service("demo", null),
                },
            ]);

        Assert.Equal(
            expected,
            plan switch
            {
                GitPreviewRejected rejected => $"refused: {rejected.Failure.GetType().Name}, {rejected.Resource?.Name}",
                GitOperationPreview accepted =>
                    $"{Action(accepted, kind, Target)}, {Action(accepted, "WebService", "demo-api")}",
                _ => Describe(plan),
            });
        // The one that exists, not the entry that a refused creation left.
        if (expected == AdoptTarget)
            Assert.Equal(found, ((GitPreviewRejected)plan!).Resource);
    }

    [Theory]
    [InlineData("RedisService", "IsolationScope")]
    [InlineData("RedisService", "ResourceGroup")]
    [InlineData("FunctionApp", "IsolationScope")]
    [InlineData("FunctionApp", "ResourceGroup")]
    public async Task A_replacement_does_not_remove_a_resource_whose_place_it_cannot_create(string kind, string place)
    {
        await Fixture.PrepareNamedCatalogAsync();
        var files = kind == "RedisService" ? RedisSnapshot() : FunctionSnapshot();
        await AssertAppliedAsync(files);
        var existing = await FindAsync(place, null);
        await ReleaseAsync(existing);

        var plan = await PlanAsync(Replacement(await FindAsync(kind, null)), files);

        AssertAdoptionRequired(plan, existing);
    }

    /// <summary>
    ///     The changes of a removal are recorded only for a resource with a source, so such a run would delete the resource and
    ///     then stop.
    /// </summary>
    [Theory]
    [InlineData(Existing.ByHand, "demo-api")]
    [InlineData(Existing.ReservedByHand, "demo-api")]
    [InlineData(Existing.ByHand, "another-name")]
    public async Task A_resource_without_a_source_is_not_replaced(Existing existing, string name)
    {
        await Fixture.PrepareNamedCatalogAsync();
        await AssertAppliedAsync(Group("demo"), Service("demo", null));
        var service = await FindAsync("WebService", null);
        await PrepareAsync("WebService", existing, service);
        var file = Service("demo", null);

        var plan = await PlanAsync(
            new GitPreviewReplacement([new GitReplacementSelection(service, service.Kind, name)]),
            [
                Group("demo"),
                file with { Content = file.Content.Replace("demo-api", name, StringComparison.Ordinal) },
            ]);

        AssertAdoptionRequired(plan, service);
    }

    /// <summary>An earlier version accepted such a plan.</summary>
    [Fact]
    public async Task An_approved_replacement_of_a_resource_without_a_source_deletes_nothing()
    {
        await Fixture.PrepareNamedCatalogAsync();
        ManifestFile[] files = [Group("demo"), Service("demo", null)];
        await AssertAppliedAsync(files);
        var service = await FindAsync("WebService", null);
        var plan = Assert.IsType<GitOperationPreview>(await PlanAsync(Replacement(service), files));
        var scheduled = Assert.IsType<GitLifecycleScheduled>(await ConfirmAsync(plan));
        await ReleaseAsync(service);
        var sources = Services.GetRequiredService<GitRepositorySources>();
        var approved = (await sources.RunAsync(Data.TenantId, source, scheduled.RunId, default))!;
        var input = Assert.IsType<GitInputLifecycle>(approved.Input);
        await Services.GetRequiredService<IMongoCollection<GitReconciliationRun>>()
            .ReplaceOneAsync(
                item => item.Id == approved.Id,
                approved with
                {
                    Input = input with
                    {
                        Plan = input.Plan with
                        {
                            Operations =
                            [
                                .. input.Plan.Operations.Select(item => item.Action == GitLifecycleAction.Replace
                                    ? item with { Expected = item.Expected! with { OwnerSourceId = null } }
                                    : item),
                            ],
                        },
                    },
                });

        await Services.GetRequiredService<RepositorySourceJob>()
            .ProcessAsync(new GitSourceIdentity(Data.TenantId, source), default);

        AssertStale((await sources.RunAsync(Data.TenantId, source, scheduled.RunId, default))!);
        await AssertActiveAsync(service);
    }

    /// <summary>An ordinary run of the branch finds the scope and is refused. The plan after it adopts the scope.</summary>
    [Fact]
    public async Task A_plan_after_a_refused_run_adopts_the_scope_and_moves_the_service()
    {
        await Fixture.PrepareNamedCatalogAsync();
        await AssertAppliedAsync(Group("demo"), Scope(Target), Service("demo", null));
        var service = await FindAsync("WebService", null);
        var scope = await FindAsync("IsolationScope", null);
        await ReleaseAsync(scope);
        ManifestFile[] files = [Group("demo"), Scope(Target), Service("demo", Target)];
        Assert.Equal(RepositoryPipelineStatus.Blocked, (await Apply(files, commit: "refused")).Status);
        Assert.NotEqual(scope, await FindAsync("IsolationScope", null));
        AssertAdoptionRequired(await PlanAsync(Replacement(service), files), scope);

        var run = await ConfirmLifecycleAsync(
            files,
            "adopted",
            new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Remove));
        Assert.True(run.State is GitRunWaitingCleanup, Describe(run));
        await ConfirmPlacementRemovalAsync(service.ResourceId);
        await Services.GetRequiredService<FinalizeWebServiceDeletion>()(Data.TenantId, service.ResourceId);
        run = await ContinueAsync(run);

        Assert.True(run.State is GitRunFinished { Completion: GitRunCompletion.ConfigurationApplied }, Describe(run));
        Assert.Equal(scope, await FindAsync("IsolationScope", null));
        var created = await WebServices.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        Assert.NotEqual(service.ResourceId, created.Id);
        Assert.Equal(
            scope.ResourceId,
            (await DbContext.ResourceDeployments.Find(item => item.ResourceId == created.Id).SingleAsync())
            .IsolationScopeId);
    }

    /// <summary>The other source declared the scope first, and its creation was refused. Nothing has the name now.</summary>
    [Theory]
    [InlineData("WebService")]
    [InlineData("RedisService")]
    public async Task A_name_that_another_source_reserved_deletes_nothing(string kind)
    {
        await Fixture.PrepareNamedCatalogAsync();
        await AssertAppliedAsync(Group("demo"), Scope(Target), File(null));
        var moving = await FindAsync(kind, null);
        var scope = await FindAsync("IsolationScope", null);
        await ReleaseAsync(scope);
        Assert.Equal(RepositoryPipelineStatus.Blocked, (await Apply([Scope(Target)], NewId())).Status);
        await EraseAsync(scope);
        ManifestFile[] files = [Group("demo"), Scope(Target), File(Target)];

        AssertReserved(await PlanAsync(Replacement(moving), files));
        AssertReserved(await PlanAsync(new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Remove), files));

        // An ordinary run of the same commit changes nothing either.
        Assert.Equal(RepositoryPipelineStatus.Blocked, (await Apply(files, commit: "moved")).Status);
        var state = (await Services.GetRequiredService<GitRepositorySources>()
            .StateAsync(Data.TenantId, source, default))!;
        var run = (await Services.GetRequiredService<GitRepositorySources>()
            .RunAsync(Data.TenantId, source, state.LatestRunId!, default))!;
        Assert.Contains(run.Diagnostics, item => item.Code == "OwnershipConflict");
        Assert.Equal(moving, await FindAsync(kind, null));
        if (kind == "WebService")
            Assert.IsType<ActiveWebServiceLifecycle>(
                (await WebServices.Find(item => item.Id == moving.ResourceId).SingleAsync()).Lifecycle);
        else
            Assert.IsType<ActiveRedisLifecycle>(
                (await Fixture.Database
                    .GetCollection<Redis>("RedisServices")
                    .Find(item => item.Id == moving.ResourceId)
                    .SingleAsync()).Lifecycle);

        ManifestFile File(string? place) => kind == "WebService" ? Service("demo", place) : Redis(place);

        static void AssertReserved(object? plan)
        {
            Assert.True(plan is GitPreviewRejected { Failure: GitDeclarationOwnershipConflict }, Describe(plan));
            Assert.Equal(Target, ((GitPreviewRejected)plan!).Resource?.Name);
        }
    }

    [Theory]
    [InlineData("ResourceGroup", Taken.ByHand)]
    [InlineData("ResourceGroup", Taken.ByHandAndDeleted)]
    [InlineData("ResourceGroup", Taken.ByAnotherSource)]
    [InlineData("ResourceGroup", Taken.ReservedByAnotherSource)]
    [InlineData("IsolationScope", Taken.ByHand)]
    [InlineData("IsolationScope", Taken.ByHandAndDeleted)]
    [InlineData("IsolationScope", Taken.ByAnotherSource)]
    [InlineData("IsolationScope", Taken.ReservedByAnotherSource)]
    [InlineData("RedisService", Taken.ReservedByAnotherSource)]
    public async Task A_run_removes_nothing_when_a_name_was_taken_after_the_approval(string place, Taken taken)
    {
        var (service, plan) = await PlanMoveAsync(place);
        var scheduled = Assert.IsType<GitLifecycleScheduled>(await ConfirmAsync(plan));
        await TakeNameAsync(place, taken);

        await Services.GetRequiredService<RepositorySourceJob>()
            .ProcessAsync(new GitSourceIdentity(Data.TenantId, source), default);

        AssertStale(
            (await Services.GetRequiredService<GitRepositorySources>()
                .RunAsync(Data.TenantId, source, scheduled.RunId, default))!);
        await AssertActiveAsync(service);
    }

    [Theory]
    [InlineData("ResourceGroup", Taken.ByHand)]
    [InlineData("ResourceGroup", Taken.ByHandAndDeleted)]
    [InlineData("ResourceGroup", Taken.ByAnotherSource)]
    [InlineData("ResourceGroup", Taken.ReservedByAnotherSource)]
    [InlineData("IsolationScope", Taken.ByHand)]
    [InlineData("IsolationScope", Taken.ByHandAndDeleted)]
    [InlineData("IsolationScope", Taken.ByAnotherSource)]
    [InlineData("IsolationScope", Taken.ReservedByAnotherSource)]
    [InlineData("RedisService", Taken.ReservedByAnotherSource)]
    public async Task A_plan_cannot_be_approved_after_a_name_was_taken(string place, Taken taken)
    {
        var (service, plan) = await PlanMoveAsync(place);
        await TakeNameAsync(place, taken);

        Assert.IsType<GitPreviewStale>(await ConfirmAsync(plan));
        await AssertActiveAsync(service);
    }

    /// <summary>
    ///     The old scope is empty only when the service is gone, so its removal starts in a later attempt. This run does not
    ///     create the service again either. The next plan does, and it can adopt what has the name.
    /// </summary>
    [Theory]
    [InlineData("ResourceGroup", false)]
    [InlineData("ResourceGroup", true)]
    [InlineData("IsolationScope", false)]
    public async Task A_run_starts_no_other_removal_after_a_name_was_taken(string place, bool erased)
    {
        await Fixture.PrepareNamedCatalogAsync();
        await AssertAppliedAsync(Group("demo"), Scope("place"), Service("demo", "place"));
        var service = await FindAsync("WebService", null);
        var scope = await FindAsync("IsolationScope", "place");
        ManifestFile[] files = place == "ResourceGroup"
            ? [Group("demo"), Group(Target), Service(Target, null)]
            : [Group("demo"), Scope(Target), Service("demo", Target)];
        var run = await ConfirmLifecycleAsync(
            files,
            "moved",
            new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Remove));
        Assert.True(run.State is GitRunWaitingCleanup, Describe(run));
        Assert.IsType<ActiveIsolationScopeLifecycleState>(await ScopeStateAsync());
        var taken = await TakeNameAsync(place, Taken.ByHand);
        await ConfirmPlacementRemovalAsync(service.ResourceId);
        await Services.GetRequiredService<FinalizeWebServiceDeletion>()(Data.TenantId, service.ResourceId);

        AssertStale(await ContinueAsync(run));
        Assert.IsType<ActiveIsolationScopeLifecycleState>(await ScopeStateAsync());

        if (erased)
            await EraseAsync(taken);
        run = await ConfirmLifecycleAsync(
            files,
            "again",
            new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Retain));
        Assert.True(run.State is GitRunFinished { Completion: GitRunCompletion.ConfigurationApplied }, Describe(run));
        Assert.NotEqual(service, await FindAsync("WebService", null));
        Assert.Equal(!erased, taken == await FindAsync(place, Target));

        async Task<IsolationScopeLifecycleState> ScopeStateAsync() =>
            (await DbContext.IsolationScopes.Find(item => item.Id == scope.ResourceId).SingleAsync()).Lifecycle;
    }

    /// <summary>The run would remove the service, and with a swap both of them, and then could not take the name.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_name_cannot_belong_to_another_resource_of_the_source(bool swap)
    {
        await Fixture.PrepareNamedCatalogAsync();
        var file = Service("demo", null);
        var other = Renamed(file);
        await AssertAppliedAsync(Group("demo"), file, other);
        var service = await FindAsync("WebService", "demo-api");
        var owner = await FindAsync("WebService", "another-name");
        var replacements = new List<GitReplacementSelection> { new(service, service.Kind, "another-name") };
        if (swap)
            replacements.Add(new GitReplacementSelection(owner, service.Kind, "demo-api"));

        var plan = await PlanAsync(
            new GitPreviewReplacement([.. replacements]),
            swap ? [Group("demo"), file, other] : [Group("demo"), other]);

        Assert.True(plan is GitPreviewRejected { Failure: GitLifecycleReplacementNameInUse }, Describe(plan));
        Assert.Equal(owner, ((GitPreviewRejected)plan!).Resource);
    }

    /// <summary>
    ///     A service with the new name existed by hand, so an ordinary run was refused and reserved the name. Then somebody
    ///     removed that service.
    /// </summary>
    [Fact]
    public async Task A_replacement_can_take_a_new_name_that_its_source_has_reserved()
    {
        await Fixture.PrepareNamedCatalogAsync();
        var file = Service("demo", null);
        var renamed = Renamed(file);
        await AssertAppliedAsync(Group("demo"), file, renamed);
        var service = await FindAsync("WebService", "demo-api");
        var byHand = await FindAsync("WebService", "another-name");
        await ReleaseAsync(byHand);
        Assert.Equal(
            RepositoryPipelineStatus.Blocked,
            (await Apply([Group("demo"), file, renamed], commit: "refused")).Status);
        await WebServices.DeleteOneAsync(item => item.Id == byHand.ResourceId);
        await DbContext.ResourceDeployments.DeleteManyAsync(item => item.ResourceId == byHand.ResourceId);
        Assert.NotEqual(byHand, await FindAsync("WebService", "another-name"));

        var run = await ConfirmLifecycleAsync(
            [Group("demo"), renamed],
            "renamed",
            new GitPreviewReplacement([new GitReplacementSelection(service, service.Kind, "another-name")]));
        Assert.True(run.State is GitRunWaitingCleanup, Describe(run));
        await ConfirmPlacementRemovalAsync(service.ResourceId);
        await Services.GetRequiredService<FinalizeWebServiceDeletion>()(Data.TenantId, service.ResourceId);
        run = await ContinueAsync(run);

        Assert.True(run.State is GitRunFinished { Completion: GitRunCompletion.ConfigurationApplied }, Describe(run));
        var created = await WebServices.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        Assert.Equal(created.Id, (await FindAsync("WebService", null)).ResourceId);
        Assert.Equal("another-name", created.Name);
    }

    /// <summary>The old service is already going, so the run can only say why the new one is missing.</summary>
    [Theory]
    [InlineData(Taken.ByHand, nameof(DeclarationAdoptionRequired))]
    [InlineData(Taken.ByAnotherSource, "OwnershipConflict")]
    [InlineData(Taken.ReservedByAnotherSource, "OwnershipConflict")]
    public async Task A_run_ends_with_the_reason_when_a_name_is_taken_while_a_removal_waits(Taken taken, string reason)
    {
        await Fixture.PrepareNamedCatalogAsync();
        await AssertAppliedAsync(Group("demo"), Service("demo", null));
        var service = await FindAsync("WebService", null);
        var run = await ConfirmLifecycleAsync(
            [Group("demo"), Group(Target), Service(Target, null)],
            "moved",
            new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Retain));
        Assert.True(run.State is GitRunWaitingCleanup, Describe(run));
        await TakeNameAsync("ResourceGroup", taken);
        await ConfirmPlacementRemovalAsync(service.ResourceId);
        await Services.GetRequiredService<FinalizeWebServiceDeletion>()(Data.TenantId, service.ResourceId);

        run = await ContinueAsync(run);

        Assert.True(run.State is GitRunFinished { Completion: GitRunCompletion.Blocked }, Describe(run));
        Assert.Contains(run.Diagnostics, item => item.Code == reason);
    }

    /// <summary>A plan that replaces the only service and creates the target: its new group or scope, or a Redis beside it.</summary>
    private async Task<(GitResourceIdentity Service, GitOperationPreview Plan)> PlanMoveAsync(string place)
    {
        await Fixture.PrepareNamedCatalogAsync();
        await AssertAppliedAsync(Group("demo"), Service("demo", null));
        var service = await FindAsync("WebService", null);
        var plan = await PlanAsync(
            place == "RedisService"
                ? Replacement(service)
                : new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Retain),
            place switch
            {
                "ResourceGroup" => [Group("demo"), Group(Target), Service(Target, null)],
                "IsolationScope" => [Group("demo"), Scope(Target), Service("demo", Target)],
                _ => [Group("demo"), Redis(null), Service("demo", null)],
            });
        return (service, Assert.IsType<GitOperationPreview>(plan));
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

    /// <summary>Somebody takes the name that the plan wants to create.</summary>
    private async Task<GitResourceIdentity> TakeNameAsync(string place, Taken taken)
    {
        var resource = new GitResourceIdentity(place, Target, NewId());
        if (taken is Taken.ByAnotherSource or Taken.ReservedByAnotherSource)
        {
            var entry = await Inventory.Find(item => item.TenantId == Data.TenantId && item.Kind == "ResourceGroup")
                .FirstAsync();
            await Inventory.InsertOneAsync(
                entry with
                {
                    Id = $"{Data.TenantId}/{place}/{Target}",
                    Kind = place,
                    Name = Target,
                    SourceId = NewId(),
                    ResourceId = resource.ResourceId,
                    Materialization = taken == Taken.ByAnotherSource
                        ? GitResourceMaterialization.Created
                        : GitResourceMaterialization.Allocated,
                });
        }

        if (taken == Taken.ReservedByAnotherSource)
            return resource;
        var group = await DbContext.ResourceGroups.Find(item => item.TenantId == Data.TenantId).FirstAsync();
        var scopeId = place == "ResourceGroup" ? NewId() : resource.ResourceId;
        if (place == "ResourceGroup")
            await DbContext.ResourceGroups.InsertOneAsync(
                group with { Id = resource.ResourceId, Name = Target, DefaultIsolationScopeId = scopeId });
        await DbContext.IsolationScopes.InsertOneAsync(
            place == "ResourceGroup"
                ? IsolationScopeFactory.CreateDefault(
                    Data.TenantId,
                    resource.ResourceId,
                    IsolationScopeFactory.DefaultOptions with { Id = scopeId })
                : IsolationScopeFactory.CreateAdditional(
                    Data.TenantId,
                    group.Id,
                    Target,
                    IsolationScopeFactory.DefaultOptions with { Id = scopeId }));
        if (taken == Taken.ByHandAndDeleted)
            await DeleteAsync(resource);
        return resource;
    }

    private static void AssertStale(GitReconciliationRun run)
    {
        Assert.True(run.State is GitRunFinished { Completion: GitRunCompletion.Blocked }, Describe(run));
        Assert.Equal(nameof(GitLifecycleApprovalStale), Assert.Single(run.Diagnostics).Code);
    }

    private async Task AssertActiveAsync(GitResourceIdentity service) => Assert.IsType<ActiveWebServiceLifecycle>(
        (await WebServices.Find(item => item.Id == service.ResourceId).SingleAsync()).Lifecycle);

    private static ManifestFile Renamed(ManifestFile file) => file with
    {
        Path = "renamed.yaml",
        Content = file.Content.Replace("demo-api", "another-name", StringComparison.Ordinal),
    };

    private static GitPreviewReplacement Replacement(params GitResourceIdentity[] resources) => new(
        [.. resources.Select(item => new GitReplacementSelection(item, item.Kind, item.Name))]);

    private static GitLifecycleAction Action(
        GitOperationPreview plan,
        string kind,
        string name) => plan.Operations.Single(item => item.Resource.Kind == kind && item.Resource.Name == name).Action;

    private static void AssertAdoptionRequired(object? plan, GitResourceIdentity existing)
    {
        Assert.True(plan is GitPreviewRejected { Failure: DeclarationAdoptionRequired }, Describe(plan));
        Assert.Equal(existing, ((GitPreviewRejected)plan!).Resource);
    }

    private async Task AssertAppliedAsync(params ManifestFile[] files) => Assert.Equal(
        RepositoryPipelineStatus.ConfigurationApplied,
        (await Apply(files)).Status);

    private async Task PrepareAsync(
        string kind,
        Existing existing,
        GitResourceIdentity? resource)
    {
        switch (existing)
        {
            case Existing.ByHand:
                await ReleaseAsync(resource!);
                break;
            case Existing.OtherSource:
                await UpdateEntryAsync(
                    resource!,
                    Builders<ManagedDeclaration>.Update.Set(item => item.SourceId, NewId()));
                break;
            case Existing.ReservedByHand or Existing.ReservedByOtherByHand:
                await UpdateEntryAsync(
                    resource!,
                    Builders<ManagedDeclaration>.Update
                        .Set(item => item.SourceId, existing == Existing.ReservedByHand ? source : NewId())
                        .Set(item => item.ResourceId, NewId())
                        .Set(item => item.Materialization, GitResourceMaterialization.Allocated));
                break;
            case Existing.Reserved or Existing.ReservedByOther:
                var entry = await Inventory.Find(item =>
                        item.TenantId == Data.TenantId && item.Kind == "ResourceGroup" && item.Name == "extra")
                    .SingleAsync();
                await Inventory.InsertOneAsync(
                    entry with
                    {
                        Id = $"{Data.TenantId}/{kind}/{Target}",
                        Kind = kind,
                        Name = Target,
                        SourceId = existing == Existing.Reserved ? source : NewId(),
                        ResourceId = NewId(),
                        Materialization = GitResourceMaterialization.Allocated,
                    });
                break;
            case Existing.Gone:
                await EraseAsync(resource!);
                break;
            case Existing.Deleted:
                await ReleaseAsync(resource!);
                await DeleteAsync(resource!);
                break;
        }
    }

    private static string NewId() => ObjectId.GenerateNewId().ToString();

    /// <summary>The resource stays, and no source manages it, as if somebody made it by hand.</summary>
    private Task ReleaseAsync(GitResourceIdentity resource) => Inventory.DeleteOneAsync(item =>
        item.TenantId == Data.TenantId && item.ResourceId == resource.ResourceId);

    private Task UpdateEntryAsync(GitResourceIdentity resource, UpdateDefinition<ManagedDeclaration> update) =>
        Inventory.UpdateOneAsync(
            item => item.TenantId == Data.TenantId && item.ResourceId == resource.ResourceId,
            update);

    private Task EraseAsync(GitResourceIdentity resource) => Fixture.Database
        .GetCollection<BsonDocument>(
            resource.Kind switch
            {
                "IsolationScope" => DbContext.IsolationScopes.CollectionNamespace.CollectionName,
                "ResourceGroup" => DbContext.ResourceGroups.CollectionNamespace.CollectionName,
                _ => "RedisServices",
            })
        .DeleteOneAsync(new BsonDocument("_id", new ObjectId(resource.ResourceId)));

    private async Task DeleteAsync(GitResourceIdentity resource)
    {
        var now = DateTime.UtcNow;
        if (resource.Kind == "IsolationScope")
            await DbContext.IsolationScopes.UpdateOneAsync(
                item => item.Id == resource.ResourceId,
                Builders<IsolationScope>.Update.Set(
                    item => item.Lifecycle,
                    new DeletingIsolationScopeLifecycleState(now)));
        else if (resource.Kind == "ResourceGroup")
            await DbContext.ResourceGroups.UpdateOneAsync(
                item => item.Id == resource.ResourceId,
                Builders<ResourceGroup>.Update.Set(
                    item => item.Lifecycle,
                    new DeletingResourceGroupLifecycleState(now)));
        else
            await Fixture.Database
                .GetCollection<Redis>("RedisServices")
                .UpdateOneAsync(
                    item => item.Id == resource.ResourceId,
                    Builders<Redis>.Update.Set(
                        item => item.Lifecycle,
                        new DeletingRedisLifecycle(now, now.AddDays(7))));
    }

    private async Task<GitResourceIdentity> FindAsync(string kind, string? name)
    {
        var found = await Inventory.Find(item =>
                item.TenantId == Data.TenantId && item.Kind == kind && (name == null || item.Name == name))
            .SingleAsync();
        return new GitResourceIdentity(found.Kind, found.Name, found.ResourceId);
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

    private static ManifestFile Redis(string? scope) => new(
        "redis.yaml",
        $$"""
          apiVersion: gitops.vpole.cloud/v1alpha1
          kind: RedisService
          metadata: { name: target }
          spec:
            resourceGroup: demo
            placement:
              computeProfile: small
              {{(scope is null ? "" : $"isolationScope: {scope}")}}
            storage: { sizeGb: 4, profile: redis-storage }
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
                Group(Target),
                Scope(Target),
            ]) with
        {
            Path = "service.yaml",
        };
}
