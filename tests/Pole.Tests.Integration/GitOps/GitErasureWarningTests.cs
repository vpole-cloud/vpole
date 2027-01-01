// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Postgres.Domain;
using Pole.Features.RedisServices.Domain;
using Pole.Features.SeaweedFS.Domain;
using Pole.Retention;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>
///     A run finishes every removal before it creates anything, so a removal that keeps data for a while stops the rest.
/// </summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed class GitErasureWarningTests(
    MongoReplicaSetFixture fixture
) : DeclarativePipelineTestBase(fixture)
{
    private static readonly TimeSpan Retention = TimeSpan.FromDays(3);

    private static readonly ManifestFile NewGroup = new(
        "new-group.yaml",
        """
        apiVersion: gitops.vpole.cloud/v1alpha1
        kind: ResourceGroup
        metadata: { name: new-group }
        spec: {}
        """);

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        services.PostConfigure<DeletedResourceSettings>(settings => settings.Retention = Retention);
    }

    [Theory]
    [InlineData("RedisService")]
    [InlineData("SeaweedFSService")]
    [InlineData("PostgresCluster")]
    public async Task A_replacement_says_that_it_waits_for_the_erasure(string kind)
    {
        var (files, resource) = await ApplyAsync(kind);

        var plan = await OperationsAsync(Replacement(resource), files);
        var alone = Assert.Single(plan, item => item.Resource == resource);
        var withMore = Assert.Single(
            await OperationsAsync(Replacement(resource), [.. files, NewGroup]),
            item => item.Resource == resource);

        Assert.Equal(new GitLifecycleErasure(Retention), alone.Erasure);
        // The binding of its first password names the old PostgreSQL, so the plan replaces it too, and it waits.
        Assert.Equal(
            kind == "PostgresCluster",
            plan.Any(item => item.Resource.Kind == "SecretBinding" && item.Action == GitLifecycleAction.Replace));
        Assert.Equal(
            kind == "PostgresCluster"
                ? ["PlanWaitsForErasure", "ReplacementWaitsForErasure"]
                : ["ReplacementWaitsForErasure"],
            Waits(alone));
        Assert.Equal(["PlanWaitsForErasure", "ReplacementWaitsForErasure"], Waits(withMore));
        Assert.Equal(withMore.Warnings.Order(StringComparer.Ordinal), withMore.Warnings);
    }

    [Theory]
    [InlineData("RedisService")]
    [InlineData("SeaweedFSService")]
    [InlineData("PostgresCluster")]
    public async Task A_removal_warns_only_when_something_else_waits_for_it(string kind)
    {
        var (files, resource) = await ApplyAsync(kind);
        var group = AdoptionManifest("ResourceGroup", files);

        var alone = Assert.Single(await OperationsAsync(Removal, group), item => item.Resource == resource);
        var withMore = await OperationsAsync(Removal, group, NewGroup);

        Assert.Equal(new GitLifecycleErasure(Retention), alone.Erasure);
        Assert.Empty(Waits(alone));
        Assert.Equal(["PlanWaitsForErasure"], Waits(Assert.Single(withMore, item => item.Resource == resource)));
        Assert.All(withMore.Where(item => item.Resource != resource), item => Assert.Null(item.Erasure));
    }

    [Theory]
    [InlineData("RedisService")]
    [InlineData("SeaweedFSService")]
    [InlineData("PostgresCluster")]
    public async Task A_kept_resource_makes_nothing_wait(string kind)
    {
        var (files, resource) = await ApplyAsync(kind);

        var kept = Assert.Single(
            await OperationsAsync(
                new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Retain),
                AdoptionManifest("ResourceGroup", files),
                NewGroup),
            item => item.Resource == resource);

        Assert.Equal(GitLifecycleAction.Retain, kept.Action);
        Assert.Null(kept.Erasure);
        Assert.Empty(Waits(kept));
    }

    /// <summary>
    ///     The first plan started the deletion, and another commit came while its run waited. The scope of the resource can
    ///     go only after it, so the new plan waits for the same deletion.
    /// </summary>
    [Theory]
    [InlineData("RedisService")]
    [InlineData("SeaweedFSService")]
    [InlineData("PostgresCluster")]
    public async Task A_removal_that_runs_already_names_its_stored_end(string kind)
    {
        var (files, resource) = await ApplyAsync(kind);
        var group = AdoptionManifest("ResourceGroup", files);
        var waiting = await ConfirmRemovalAsync([group], "removed");
        Assert.IsType<GitRunWaitingCleanup>(waiting.State);
        var end = await StoredEndAsync(resource);

        var plan = await OperationsAsync(Removal, group, NewGroup);

        Assert.Contains(
            plan,
            item => item.Resource.Kind == "IsolationScope" && item.Action == GitLifecycleAction.Remove);
        var removal = Assert.Single(plan, item => item.Resource == resource);
        Assert.Equal(new GitLifecycleErasure(Retention, end), removal.Erasure);
        Assert.Equal(["PlanWaitsForErasure"], Waits(removal));
    }

    private async Task<DateTime> StoredEndAsync(GitResourceIdentity resource) => resource.Kind switch
    {
        "RedisService" => Assert.IsType<DeletingRedisLifecycle>(
                (await RedisResources.Find(item => item.Id == resource.ResourceId).SingleAsync()).Lifecycle)
            .DeletionDeadlineUtc,
        "SeaweedFSService" => Assert.IsType<DeletingSeaweedFSLifecycle>(
                (await SeaweedFSInstances.Find(item => item.Id == resource.ResourceId).SingleAsync()).Lifecycle)
            .DeletionDeadlineUtc,
        _ => Assert.IsType<DeletingPostgresClusterLifecycle>(
                (await PostgresResources.Find(item => item.Id == resource.ResourceId).SingleAsync()).Lifecycle)
            .DeletionDeadlineUtc,
    };

    private static GitPreviewResourceChanges Removal => new(GitPreviewRemovalDisposition.Remove);

    private static GitPreviewReplacement Replacement(GitResourceIdentity resource) =>
        new([new GitReplacementSelection(resource, resource.Kind, resource.Name)]);

    private static string[] Waits(GitPreviewOperation operation) => operation.Warnings
        .Where(item => item.EndsWith("WaitsForErasure", StringComparison.Ordinal))
        .ToArray();

    private async Task<(ManifestFile[] Files, GitResourceIdentity Resource)> ApplyAsync(string kind)
    {
        await Fixture.PrepareNamedCatalogAsync();
        if (kind == "PostgresCluster")
        {
            var cluster = await InitializePostgres();
            return (PostgresSnapshot(), new GitResourceIdentity(kind, cluster.Name, cluster.Id));
        }

        var files = kind == "RedisService" ? RedisSnapshot() : ScopedSeaweedFS();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        return (files, (await OperationsAsync(Removal, NewGroup)).Single(item => item.Resource.Kind == kind).Resource);
    }

    private static ManifestFile[] ScopedSeaweedFS() =>
    [
        .. SeaweedFSSnapshot()
            .Select(file => file with
            {
                Content = file.Content.Replace(
                    "computeProfile: small",
                    "computeProfile: small\n    isolationScope: media",
                    StringComparison.Ordinal),
            }),
        new(
            "media.yaml",
            """
            apiVersion: gitops.vpole.cloud/v1alpha1
            kind: IsolationScope
            metadata: { name: media }
            spec: { resourceGroup: objects }
            """),
    ];

    private async Task<IReadOnlyList<GitPreviewOperation>> OperationsAsync(
        GitPreviewIntent intent,
        params ManifestFile[] files)
    {
        var plan = await PlanAsync(intent, files);
        Assert.True(plan is GitOperationPreview, Describe(plan));
        return ((GitOperationPreview)plan!).Operations;
    }
}
