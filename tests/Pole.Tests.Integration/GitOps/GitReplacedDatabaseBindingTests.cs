// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.GitOps.Application.Lifecycle;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>A new major version replaces the database, and the same commit gives its binding another name.</summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed class GitReplacedDatabaseBindingTests(
    MongoReplicaSetFixture fixture
) : DeclarativePipelineTestBase(fixture)
{
    [Fact]
    public async Task A_plan_that_removes_the_old_binding_of_a_replaced_database_is_accepted()
    {
        await SeedPostgresPlanningCatalog();
        await InitializePostgres();

        var plan = await PlanAsync(
            new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Remove),
            [UpgradedWithAnotherBinding()]);

        Assert.True(plan is GitOperationPreview, Describe(plan));
        Assert.Contains(
            ((GitOperationPreview)plan!).Operations,
            item => item.Resource.Kind == "PostgresCluster" && item.Action == GitLifecycleAction.Replace);
    }

    [Fact]
    public async Task A_plan_that_keeps_the_old_binding_of_a_replaced_database_names_both()
    {
        await SeedPostgresPlanningCatalog();
        var database = await InitializePostgres();

        var plan = await PlanAsync(
            new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Retain),
            [UpgradedWithAnotherBinding()]);

        var rejected = Assert.IsType<GitPreviewRejected>(plan);
        Assert.True(rejected.Failure is GitLifecycleDependencyRetained, Describe(plan));
        var blocker = Assert.Single(((GitLifecycleDependencyRetained)rejected.Failure).Blockers!.Items);
        Assert.Equal(new ResourceAddress("SecretBinding", "database-bootstrap"), blocker.Dependent.Address);
        Assert.Equal(database.Id, blocker.Required.ResourceId);
        Assert.Equal(GitLifecycleBlockerManager.ThisSourceKept, blocker.ManagedBy);
    }

    /// <summary>What the message about a kept binding advises.</summary>
    [Fact]
    public async Task An_approved_plan_that_removes_the_old_binding_replaces_the_database()
    {
        await SeedPostgresPlanningCatalog();
        var old = await InitializePostgres();

        var waiting = await ConfirmLifecycleAsync(
            [UpgradedWithAnotherBinding()],
            "upgraded",
            new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Remove));
        Assert.True(waiting.State is GitRunWaitingCleanup, Describe(waiting));
        await FinalizePostgresAsync(old);
        var finished = await ContinueAsync(waiting);

        Assert.True(
            finished.State is GitRunFinished { Completion: GitRunCompletion.ConfigurationApplied },
            Describe(finished));
        Assert.NotEqual(
            old.Id,
            (await PostgresResources.Find(item => item.TenantId == Data.TenantId).SingleAsync()).Id);
        var binding = Assert.Single(
            (await Secrets.Find(item => item.TenantId == Data.TenantId && item.Name == "database-auth").SingleAsync())
            .Bindings);
        Assert.Equal("moved-bootstrap", binding.Name);
    }

    private static ManifestFile UpgradedWithAnotherBinding()
    {
        var file = PostgresSnapshot(version: 17)[0];
        return file with
        {
            Content = file.Content.Replace("database-bootstrap", "moved-bootstrap", StringComparison.Ordinal),
        };
    }
}
