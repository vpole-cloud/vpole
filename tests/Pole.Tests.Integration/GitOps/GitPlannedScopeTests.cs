// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Features.GitOps.Application.Lifecycle;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Features.ResourceGroups.Application.ResourceGroups;
using Pole.Features.WebServices.Application.Lifecycle;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>
///     A resource never changes its resource group or isolation scope, so a move into one that the same commit adds is
///     always a replacement for a person to approve.
/// </summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed class GitPlannedScopeTests(
    MongoReplicaSetFixture fixture
) : DeclarativePipelineTestBase(fixture)
{
    // The database moves to the new scope and takes its password from a new Secret there.
    [Fact]
    public async Task A_plan_replaces_a_database_that_moves_to_a_scope_of_the_same_commit()
    {
        await SeedPostgresPlanningCatalog();
        await InitializePostgres();
        var documents = PostgresSnapshot()[0].Content.Split("\n---\n");
        var secret = Moved(documents[2]);
        documents[0] = Moved(documents[0]);
        documents[1] = documents[1].Replace("database-", "moved-", StringComparison.Ordinal);

        var plan = await PlanAsync(
            GitPreviewRemovalDisposition.Remove,
            new ManifestFile("postgres.yaml", string.Join("\n---\n", documents.Append(secret))),
            Scope("postgres-group"));

        AssertReplaced(plan, "PostgresCluster");

        static string Moved(string document) => document
            .Replace("private-data", "other-scope", StringComparison.Ordinal)
            .Replace("database-auth", "moved-auth", StringComparison.Ordinal);
    }

    // Every name stays the same, so the Secret and its binding are replaced together with the database.
    [Fact]
    public async Task A_plan_replaces_a_database_and_its_secret_that_move_and_keep_their_names()
    {
        await SeedPostgresPlanningCatalog();
        await InitializePostgres();
        var documents = PostgresSnapshot()[0].Content.Split("\n---\n");
        documents[0] = documents[0].Replace("private-data", "other-scope", StringComparison.Ordinal);
        documents[2] = documents[2].Replace("private-data", "other-scope", StringComparison.Ordinal);

        var plan = await PlanAsync(
            GitPreviewRemovalDisposition.Retain,
            new ManifestFile("postgres.yaml", string.Join("\n---\n", documents)),
            Scope("postgres-group"));

        AssertReplaced(plan, "PostgresCluster", "Secret", "SecretBinding");
    }

    [Theory]
    [InlineData("RedisService")]
    [InlineData("SeaweedFSService")]
    [InlineData("WebService")]
    [InlineData("FunctionApp")]
    [InlineData("Secret")]
    [InlineData("TelemetryDestination")]
    public async Task A_plan_replaces_a_resource_that_moves_to_a_scope_of_the_same_commit(string kind)
    {
        await Fixture.PrepareNamedCatalogAsync();
        await AssertAppliedAsync(Declared(kind, null));

        var plan = await PlanAsync(GitPreviewRemovalDisposition.Retain, Declared(kind, "other-scope"));

        AssertReplaced(plan, kind);
    }

    [Theory]
    [InlineData("RedisService")]
    [InlineData("SeaweedFSService")]
    [InlineData("WebService")]
    [InlineData("FunctionApp")]
    [InlineData("Secret")]
    [InlineData("TelemetryDestination")]
    [InlineData("IsolationScope")]
    public async Task A_plan_replaces_a_resource_that_moves_to_a_group_of_the_same_commit(string kind)
    {
        await Fixture.PrepareNamedCatalogAsync();
        var files = Declared(kind, null);
        await AssertAppliedAsync(files);
        var moved = AdoptionManifest(kind, files);

        var plan = await PlanAsync(
            GitPreviewRemovalDisposition.Retain,
            [
                AdoptionManifest("ResourceGroup", files) with { Path = "group.yaml" },
                moved with
                {
                    Content = moved.Content.Replace(
                        $"\"resourceGroup\":\"{GroupOf(kind)}\"",
                        "\"resourceGroup\":\"other-group\"",
                        StringComparison.Ordinal),
                },
                new ManifestFile(
                    "other-group.yaml",
                    """
                    apiVersion: gitops.vpole.cloud/v1alpha1
                    kind: ResourceGroup
                    metadata: { name: other-group }
                    spec: {}
                    """),
            ]);

        AssertReplaced(plan, kind);
    }

    /// <summary>The commit gives the scope another name, so it removes the scope that the resource leaves.</summary>
    [Theory]
    [InlineData("RedisService", GitPreviewRemovalDisposition.Remove)]
    [InlineData("SeaweedFSService", GitPreviewRemovalDisposition.Remove)]
    [InlineData("WebService", GitPreviewRemovalDisposition.Remove)]
    [InlineData("FunctionApp", GitPreviewRemovalDisposition.Remove)]
    [InlineData("RedisService", GitPreviewRemovalDisposition.Retain)]
    [InlineData("WebService", GitPreviewRemovalDisposition.Retain)]
    public async Task A_plan_replaces_a_resource_whose_scope_gets_another_name(
        string kind,
        GitPreviewRemovalDisposition removal)
    {
        await Fixture.PrepareNamedCatalogAsync();
        await AssertAppliedAsync(Declared(kind, "other-scope"));

        var plan = await PlanAsync(removal, Renamed(Declared(kind, "other-scope")));

        AssertReplaced(plan, kind);
        Assert.Contains(
            ((GitOperationPreview)plan!).Operations,
            item => item.Resource.Name == "other-scope" && item.Action.ToString() == removal.ToString());
    }

    /// <summary>The old scope has the same name, and the resource in it still goes to the new one.</summary>
    [Theory]
    [InlineData("RedisService")]
    [InlineData("WebService")]
    public async Task A_plan_that_replaces_a_scope_replaces_the_resource_in_it(string kind)
    {
        await Fixture.PrepareNamedCatalogAsync();
        var files = Declared(kind, "other-scope");
        await AssertAppliedAsync(files);
        var scope = await Services.GetRequiredService<IMongoCollection<ManagedDeclaration>>()
            .Find(item => item.TenantId == Data.TenantId && item.Kind == "IsolationScope" && item.Name == "other-scope")
            .SingleAsync();

        var plan = await PlanAsync(
            new GitPreviewReplacement(
            [
                new GitReplacementSelection(
                    new GitResourceIdentity(scope.Kind, scope.Name, scope.ResourceId),
                    scope.Kind,
                    scope.Name),
            ]),
            files);

        AssertReplaced(plan, "IsolationScope", kind);
    }

    [Fact]
    public async Task An_approved_plan_moves_a_service_to_the_scope_with_another_name()
    {
        await Fixture.PrepareNamedCatalogAsync();
        await AssertAppliedAsync(Declared("WebService", "other-scope"));
        var old = await WebServices.Find(item => item.TenantId == Data.TenantId).SingleAsync();

        var run = await ConfirmLifecycleAsync(
            Renamed(Declared("WebService", "other-scope")),
            "renamed",
            new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Remove));
        Assert.True(run.State is GitRunWaitingCleanup, Describe(run));
        await ConfirmPlacementRemovalAsync(old.Id);
        Assert.IsType<WebServiceDeletionFinalized>(
            (await Services.GetRequiredService<FinalizeWebServiceDeletion>()(old.TenantId, old.Id)).Value);
        await AssertStillWaitingAsync(run);
        await FinalizeScopeAsync("other-scope");
        run = await ContinueAsync(run);

        Assert.True(run.State is GitRunFinished { Completion: GitRunCompletion.ConfigurationApplied }, Describe(run));
        var created = await WebServices.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        Assert.NotEqual(old.Id, created.Id);
        await AssertPlacedInNewScopeAsync(created.Id, "renamed-scope");
        Assert.False(
            await DbContext.IsolationScopes
                .Find(item => item.TenantId == Data.TenantId && item.Name == "other-scope")
                .AnyAsync());
    }

    private static ManifestFile[] Renamed(ManifestFile[] files) => files.Select(file => file with
        {
            Content = file.Content.Replace("other-scope", "renamed-scope", StringComparison.Ordinal),
        })
        .ToArray();

    [Fact]
    public async Task A_plan_replaces_a_backup_destination_that_moves_to_a_scope_of_the_same_commit()
    {
        await Fixture.PrepareNamedCatalogAsync();
        var group = IsolationSnapshot("backup-group");
        Assert.Equal(RepositoryPipelineStatus.Blocked, (await Apply([.. group, .. Backup("tenant-private")])).Status);
        await Supply("test-value");
        await AssertAppliedAsync([.. group, .. Backup("tenant-private")]);

        var plan = await PlanAsync(
            GitPreviewRemovalDisposition.Retain,
            [.. group, .. Backup("other-scope"), Scope("backup-group")]);

        AssertReplaced(plan, "BackupDestination");
    }

    // The group leaves the source, so the commit needs a plan although the service itself is new.
    [Theory]
    [InlineData("WebService")]
    [InlineData("FunctionApp")]
    [InlineData("RedisService")]
    public async Task A_plan_creates_a_resource_in_a_scope_of_the_same_commit(string kind)
    {
        await Fixture.PrepareNamedCatalogAsync();
        await AssertAppliedAsync(
            new ManifestFile(
                "spare.yaml",
                """
                apiVersion: gitops.vpole.cloud/v1alpha1
                kind: ResourceGroup
                metadata: { name: spare }
                spec: {}
                """));

        var plan = await PlanAsync(GitPreviewRemovalDisposition.Remove, Declared(kind, "other-scope"));

        Assert.True(plan is GitOperationPreview, Describe(plan));
        Assert.Contains(
            ((GitOperationPreview)plan!).Operations,
            item => item.Resource.Kind == kind && item.Action == GitLifecycleAction.Apply);
    }

    /// <summary>The scope is created first, then the service in it, after the old service is gone.</summary>
    [Fact]
    public async Task An_approved_plan_creates_the_scope_and_the_service_in_it()
    {
        await Fixture.PrepareNamedCatalogAsync();
        await AssertAppliedAsync(Declared("WebService", null));
        var old = await WebServices.Find(item => item.TenantId == Data.TenantId).SingleAsync();

        var waiting = await ConfirmLifecycleAsync(
            Declared("WebService", "other-scope"),
            "moved",
            new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Retain));
        Assert.True(waiting.State is GitRunWaitingCleanup, Describe(waiting));
        await ConfirmPlacementRemovalAsync(old.Id);
        Assert.IsType<WebServiceDeletionFinalized>(
            (await Services.GetRequiredService<FinalizeWebServiceDeletion>()(old.TenantId, old.Id)).Value);
        var finished = await ContinueAsync(waiting);

        Assert.True(
            finished.State is GitRunFinished { Completion: GitRunCompletion.ConfigurationApplied },
            Describe(finished));
        var created = await WebServices.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        Assert.NotEqual(old.Id, created.Id);
        Assert.Equal(old.Name, created.Name);
        await AssertPlacedInNewScopeAsync(created.Id);
    }

    [Fact]
    public async Task An_approved_plan_creates_the_scope_and_the_database_in_it()
    {
        await SeedPostgresPlanningCatalog();
        var old = await InitializePostgres();
        var documents = PostgresSnapshot()[0].Content.Split("\n---\n");
        var secret = Moved(documents[2]);
        documents[0] = Moved(documents[0]);
        documents[1] = documents[1].Replace("database-", "moved-", StringComparison.Ordinal);

        var waiting = await ConfirmLifecycleAsync(
            [
                new ManifestFile("postgres.yaml", string.Join("\n---\n", documents.Append(secret))),
                Scope("postgres-group")
            ],
            "moved",
            new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Remove));
        Assert.True(waiting.State is GitRunWaitingCleanup, Describe(waiting));
        await FinalizePostgresAsync(old);
        var stopped = await ContinueAsync(waiting);

        // The new database exists and waits for the value of its new Secret.
        Assert.DoesNotContain(stopped.Diagnostics, item => item.Code == nameof(GitLifecycleApprovalStale));
        var created = await PostgresResources.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        Assert.NotEqual(old.Id, created.Id);
        Assert.Equal(old.Name, created.Name);
        await AssertPlacedInNewScopeAsync(created.Id);

        static string Moved(string document) => document
            .Replace("private-data", "other-scope", StringComparison.Ordinal)
            .Replace("database-auth", "moved-auth", StringComparison.Ordinal);
    }

    /// <summary>A prune policy may delete, but only a person may approve a replacement.</summary>
    [Fact]
    public async Task A_policy_cannot_approve_a_move_to_a_scope_of_the_same_commit()
    {
        await Fixture.PrepareNamedCatalogAsync();
        await AssertAppliedAsync(Declared("WebService", null));

        var plan = await PlanAsync(GitPreviewRemovalDisposition.Remove, Declared("WebService", "other-scope"));

        AssertReplaced(plan, "WebService");
        Assert.False(((GitOperationPreview)plan!).CanAuthorizePrune());
    }

    [Theory]
    [InlineData("WebService")]
    [InlineData("RedisService")]
    [InlineData("Secret")]
    public async Task A_plan_refuses_to_adopt_a_resource_into_a_scope_that_it_creates(string kind)
    {
        await Fixture.PrepareNamedCatalogAsync();
        await AssertAppliedAsync(Declared(kind, null));
        var owned = await Services.GetRequiredService<IMongoCollection<ManagedDeclaration>>()
            .Find(item => item.TenantId == Data.TenantId && item.Kind == kind)
            .SingleAsync();
        await Services.GetRequiredService<IMongoCollection<ManagedDeclaration>>()
            .DeleteOneAsync(item => item.Id == owned.Id);

        var plan = await PlanAsync(
            new GitPreviewAdoption([new GitResourceIdentity(kind, owned.Name, owned.ResourceId)]),
            Declared(kind, "other-scope"));

        Assert.True(plan is GitPreviewRejected { Failure: GitLifecycleAdoptionPlacementNotCreated }, Describe(plan));
        Assert.Equal(owned.ResourceId, ((GitPreviewRejected)plan!).Resource!.ResourceId);
    }

    private async Task FinalizeScopeAsync(string name)
    {
        var scope = await DbContext.IsolationScopes
            .Find(item => item.TenantId == Data.TenantId && item.Name == name)
            .SingleAsync();
        foreach (var cell in await DbContext.RuntimeCells.Find(item => item.IsolationScopeId == scope.Id).ToListAsync())
            await DbContext.RuntimeCells.ReplaceOneAsync(
                item => item.Id == cell.Id,
                cell.MarkDeleted(cell.DesiredGeneration, cell.UpdatedAtUtc.AddSeconds(1)));
        await Services.GetRequiredService<FinalizeResourceGroupDeletion>()(
            Data.TenantId,
            scope.ResourceGroupId,
            scope.Id);
    }

    private async Task AssertPlacedInNewScopeAsync(string resourceId, string name = "other-scope")
    {
        var scope = await DbContext.IsolationScopes
            .Find(item => item.TenantId == Data.TenantId && item.Name == name)
            .SingleAsync();
        var placement = await DbContext.ResourceDeployments.Find(item => item.ResourceId == resourceId).SingleAsync();
        Assert.Equal(scope.Id, placement.IsolationScopeId);
    }

    private static string GroupOf(string kind) => kind switch
    {
        "RedisService" => "redis-group",
        "SeaweedFSService" => "objects",
        "WebService" => "demo",
        "FunctionApp" => "function-group",
        _ => "scope-group",
    };

    /// <summary>The resource in the default scope of its group, or in a new scope.</summary>
    private ManifestFile[] Declared(string kind, string? scope)
    {
        ManifestFile[] files = kind switch
        {
            "RedisService" => RedisSnapshot(scope: scope),
            "SeaweedFSService" => SeaweedFSSnapshot()
                .Select(file => file with
                {
                    Content = scope is null
                        ? file.Content
                        : file.Content.Replace(
                            "computeProfile: small",
                            $"computeProfile: small\n    isolationScope: {scope}",
                            StringComparison.Ordinal),
                })
                .ToArray(),
            "WebService" => StageFiveWebSnapshot(spec =>
            {
                if (scope is not null)
                    spec["placement"]!["isolationScope"] = scope;
            }),
            "FunctionApp" => FunctionSnapshot(scope: scope),
            "IsolationScope" => IsolationSnapshot(),
            "Secret" => [.. IsolationSnapshot(), InScope(kind, "keys: [password]")],
            "TelemetryDestination" =>
            [
                .. IsolationSnapshot(),
                InScope(
                    kind,
                    "external: { endpoint: http://collector.example, protocol: HttpProtobuf, tls: { mode: Insecure } }"),
            ],
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };
        return scope is null ? files : [.. files, Scope(GroupOf(kind))];

        ManifestFile InScope(string resource, string spec) => new(
            "resource.yaml",
            $$"""
              apiVersion: gitops.vpole.cloud/v1alpha1
              kind: {{resource}}
              metadata: { name: moving }
              spec:
                resourceGroup: scope-group
                {{(scope is null ? "" : $"isolationScope: {scope}")}}
                {{spec}}
              """);
    }

    private static ManifestFile Scope(string group) => new(
        "other-scope.yaml",
        $$"""
          apiVersion: gitops.vpole.cloud/v1alpha1
          kind: IsolationScope
          metadata: { name: other-scope }
          spec: { resourceGroup: {{group}} }
          """);

    private static ManifestFile[] Backup(string scope) =>
    [
        new(
            "backup.yaml",
            $$"""
              apiVersion: gitops.vpole.cloud/v1alpha1
              kind: Secret
              metadata: { name: storage-keys }
              spec:
                resourceGroup: backup-group
                isolationScope: {{scope}}
                keys: [access, secret]
              ---
              apiVersion: gitops.vpole.cloud/v1alpha1
              kind: BackupDestination
              metadata: { name: archives }
              spec:
                resourceGroup: backup-group
                isolationScope: {{scope}}
                endpoint: https://storage.example
                bucket: tenant-db
                prefix: archives
                credentials: { secret: storage-keys, accessKeyIdKey: access, secretAccessKeyKey: secret }
              ---
              apiVersion: gitops.vpole.cloud/v1alpha1
              kind: SecretBinding
              metadata: { name: archives-access }
              spec:
                secret: storage-keys
                consumer: { kind: BackupDestination, name: archives }
                usage: BackupStorage
                keyMappings: { access: access, secret: secret }
              """),
    ];

    private async Task AssertAppliedAsync(params ManifestFile[] files)
    {
        var applied = await Apply(files);
        Assert.True(
            applied.Status == RepositoryPipelineStatus.ConfigurationApplied,
            string.Join(", ", (await Pipeline.LatestAsync(source)).Diagnostics.Select(item => item.ToString())));
    }

    private Task<object?> PlanAsync(GitPreviewRemovalDisposition removal, params ManifestFile[] files) =>
        PlanAsync(new GitPreviewResourceChanges(removal), files);

    private static void AssertReplaced(object? outcome, params string[] kinds)
    {
        Assert.True(outcome is GitOperationPreview, Describe(outcome));
        var replaced = ((GitOperationPreview)outcome!).Operations
            .Where(item => item.Action == GitLifecycleAction.Replace)
            .ToArray();
        foreach (var kind in kinds)
            Assert.Contains("IdentityWillChange", Assert.Single(replaced, item => item.Resource.Kind == kind).Warnings);
    }
}
