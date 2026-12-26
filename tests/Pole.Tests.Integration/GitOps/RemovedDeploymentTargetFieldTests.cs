// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.GitOps.Application.Jobs;
using Pole.Features.GitOps.Application.Lifecycle;
using Pole.Features.GitOps.Application.Mongo;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Testing;
using Pole.Tests.Integration.Infrastructure;
using Xunit;
using MongoReplicaSetFixture = Pole.Tests.Integration.Infrastructure.MongoReplicaSetFixture;

namespace Pole.Tests.Integration.GitOps;

/// <summary>
///     Manifests no longer name the cluster. One that still does is refused, and a resource that was created from such a
///     manifest stays as it is: nothing restarts and no revision is added.
/// </summary>
[Collection(IntegrationTestCollection.Global)]
public sealed class RemovedDeploymentTargetFieldTests(
    MongoReplicaSetFixture fixture
) : IsolatedDeclarativePipelineTestBase(fixture)
{
    private const string PlacementField = "spec.placement.deploymentTarget";

    private const string SpecField = "spec.deploymentTarget";

    private static readonly Dictionary<string, string> Fields = new(StringComparer.Ordinal)
    {
        ["WebService"] = PlacementField,
        ["FunctionApp"] = PlacementField,
        ["PostgresCluster"] = PlacementField,
        ["RedisService"] = PlacementField,
        ["SeaweedFSService"] = PlacementField,
        ["DomainZone"] = SpecField,
        ["HostnameBinding"] = SpecField,
    };

    private IMongoCollection<GitReconciliationRun> Runs =>
        Fixture.Database.GetCollection<GitReconciliationRun>("GitReconciliationRuns");

    private ManifestCompiler Compiler => Services.GetRequiredService<ManifestCompiler>();

    [Fact]
    public void Every_kind_that_had_the_field_reports_it_by_name()
    {
        var examples = RepositoryExampleFiles.Read("src/features/GitOps/examples", "")
            .SelectMany(file => Compiler.Compile([new ManifestFile(file.Path, file.Content)]).Declarations)
            .GroupBy(item => item.Address.Kind)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        foreach (var (kind, field) in Fields)
        {
            var declaration = examples[kind];
            var spec = WithField(kind, declaration.Spec.GetRawText());
            var compiled = Compiler.Compile(
            [
                new ManifestFile(
                    "manifest.yaml",
                    new JsonObject
                    {
                        ["apiVersion"] = ManifestCompiler.ApiVersion,
                        ["kind"] = kind,
                        ["metadata"] = new JsonObject { ["name"] = declaration.Address.Name },
                        ["spec"] = JsonNode.Parse(spec),
                    }.ToJsonString()),
            ]);
            var stored = Compiler.Restore(
                ManifestCompiler.ApiVersion,
                [new AcceptedManifestDeclaration(kind, declaration.Address.Name, spec)]);

            foreach (var snapshot in new[] { compiled, stored })
            {
                var diagnostic = Assert.Single(snapshot.Diagnostics);
                Assert.Equal((field, "FieldRemoved"), (diagnostic.Field, diagnostic.Code));
            }
        }
    }

    [Fact]
    public async Task Redis()
    {
        await AssertAppliedAsync(RedisSnapshot());
        await AssertUpgradeChangesNothingAsync(RedisSnapshot());
    }

    [Fact]
    public async Task SeaweedFS()
    {
        await AssertAppliedAsync(SeaweedFSSnapshot());
        await AssertUpgradeChangesNothingAsync(SeaweedFSSnapshot());
    }

    [Fact]
    public async Task Functions()
    {
        await AssertAppliedAsync(FunctionSnapshot());
        await AssertUpgradeChangesNothingAsync(FunctionSnapshot());
    }

    [Fact]
    public async Task Postgres()
    {
        await InitializePostgres();
        await AssertUpgradeChangesNothingAsync(PostgresSnapshot());
    }

    [Fact]
    public async Task Web_services_with_a_zone_and_a_hostname()
    {
        await EnablePublicWebTargetAsync();
        ManifestFile[] files = [.. StageFiveWebSnapshot(spec => spec["exposure"] = "Public"), .. HostnameSnapshot()];
        await AssertAppliedAsync(files);
        await AssertUpgradeChangesNothingAsync(files);
    }

    /// <summary>A plan reads the last accepted commit, so an old one must refuse it instead of failing with an exception.</summary>
    [Fact]
    public async Task A_plan_from_an_old_commit_is_refused()
    {
        await AssertAppliedAsync(RedisSnapshot());
        await StoreWithFieldAsync();
        var run = await Pipeline.LatestAsync(source);
        var snapshot = Assert.IsType<GitInputAccepted>(run.Input).Snapshot;
        var references = Services.GetRequiredService<GitLifecyclePreviewReferences>();
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();

        var read = await references.ResolveAsync(
            Data.TenantId,
            snapshot,
            snapshot.Resources.Single(item => item.Kind == "RedisService"),
            [],
            session,
            default);

        Assert.IsType<StoredSnapshotInvalid>(Assert.IsType<DeclarationReadBlocked>(read.Value).Failure);
    }

    /// <summary>The upgrade can come before a person confirms a plan, or between that and its run.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_plan_made_before_the_upgrade_is_out_of_date(bool confirmed)
    {
        await AssertAppliedAsync(RedisSnapshot());
        var identity = new GitSourceIdentity(Data.TenantId, source);
        var stored = await Fixture.Database
            .GetCollection<RepositorySource>("GitRepositorySources")
            .Find(item => item.Id == source)
            .SingleAsync();
        repository.Publish(
            stored.Repository.ExternalRepositoryId,
            RedisSnapshot()
                .Select(file => file with
                {
                    Content = file.Content.Replace("[production, cache]", "[changed]", StringComparison.Ordinal),
                })
                .ToArray(),
            "changed");
        var previews = Services.GetRequiredService<GitLifecyclePreviews>();
        var preview = Assert.IsType<GitOperationPreview>(
            (await previews.CreateAsync(
                new CreateLifecyclePreview(
                    identity,
                    stored.Revision,
                    new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Retain)),
                default)).Value);
        if (!confirmed)
            await Fixture.Database
                .GetCollection<GitOperationPreview>("GitOperationPreviews")
                .UpdateOneAsync(
                    item => item.Id == preview.Id,
                    Builders<GitOperationPreview>.Update.Set(item => item.Source, WithField(preview.Source)));
        var before = await StateAsync();

        var confirmation = await previews.ConfirmAsync(
            new ConfirmLifecyclePreview(identity, preview.Id, preview.Revision, Data.UserId),
            TestAuditActors.User,
            default);

        if (!confirmed)
        {
            Assert.IsType<GitPreviewStale>(confirmation.Value);
            return;
        }

        var runId = Assert.IsType<GitLifecycleScheduled>(confirmation.Value).RunId;
        var run = await Runs.Find(item => item.Id == runId).SingleAsync();
        var plan = Assert.IsType<GitInputLifecycle>(run.Input).Plan;
        await Runs.UpdateOneAsync(
            item => item.Id == runId,
            Builders<GitReconciliationRun>.Update.Set(
                item => item.Input,
                new GitInputLifecycle(plan with { Source = WithField(plan.Source) })));

        await Services.GetRequiredService<RepositorySourceJob>().ProcessAsync(identity, default);

        var finished = await Pipeline.LatestAsync(source);
        Assert.Equal(runId, finished.Id);
        Assert.IsType<GitRunFinished>(finished.State);
        Assert.NotEmpty(finished.Diagnostics);
        Assert.Equal(before, await StateAsync());
    }

    /// <summary>Whoever only wants to disconnect the source needs no new commit. Any other plan does.</summary>
    [Fact]
    public async Task A_source_with_the_field_can_only_be_detached()
    {
        await AssertAppliedAsync(RedisSnapshot());
        await StoreWithFieldAsync();
        var identity = new GitSourceIdentity(Data.TenantId, source);
        var stored = await Fixture.Database
            .GetCollection<RepositorySource>("GitRepositorySources")
            .Find(item => item.Id == source)
            .SingleAsync();
        repository.Publish(
            stored.Repository.ExternalRepositoryId,
            RedisSnapshot().Select(WithField).ToArray(),
            "with the field");
        var previews = Services.GetRequiredService<GitLifecyclePreviews>();
        var before = await StateAsync();

        var changes = await previews.CreateAsync(
            new CreateLifecyclePreview(
                identity,
                stored.Revision,
                new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Retain)),
            default);
        Assert.Equal("SnapshotInvalid", Assert.IsType<GitPreviewReadFailed>(changes.Value).Code);

        var preview = Assert.IsType<GitOperationPreview>(
            (await previews.CreateAsync(
                new CreateLifecyclePreview(identity, stored.Revision, new GitPreviewDetachSource()),
                default)).Value);
        Assert.IsType<GitLifecycleScheduled>(
            (await previews.ConfirmAsync(
                new ConfirmLifecyclePreview(identity, preview.Id, preview.Revision, Data.UserId),
                TestAuditActors.User,
                default)).Value);
        await Services.GetRequiredService<RepositorySourceJob>().ProcessAsync(identity, default);

        Assert.Equal(0, await Inventory.CountDocumentsAsync(item => item.SourceId == source));
        Assert.Equal(before, await StateAsync());
    }

    private async Task AssertUpgradeChangesNothingAsync(ManifestFile[] files)
    {
        await StoreWithFieldAsync();
        var before = await StateAsync();

        // The same commit again: its stored form is not readable any more, and nothing is touched.
        var latest = await Pipeline.LatestAsync(source);
        Assert.Equal(RepositoryPipelineStatus.Failed, (await Apply(files)).Status);
        var failed = await Pipeline.LatestAsync(source);
        Assert.NotEqual(latest.Id, failed.Id);
        Assert.Contains(failed.Diagnostics, item => item.Code == nameof(StoredSnapshotInvalid));
        Assert.Equal(before, await StateAsync());

        // A commit that still has the field.
        var refused = await Apply(files.Select(WithField).ToArray(), commit: "still with the field");
        Assert.Equal(RepositoryPipelineStatus.InvalidSnapshot, refused.Status);
        Assert.Equal(before, await StateAsync());

        // The commit that removes the field.
        await AssertAppliedAsync(files, "without the field");
        Assert.Equal(before, await StateAsync());
    }

    private async Task AssertAppliedAsync(ManifestFile[] files, string commit = "snapshot")
    {
        var result = await Apply(files, commit: commit);
        Assert.True(
            result.Status == RepositoryPipelineStatus.ConfigurationApplied,
            $"{result.Status}: {JsonSerializer.Serialize(result.Snapshot.Diagnostics)}");
    }

    /// <summary>Rewrites what vPole stored for the source to the form of a version that still had the field.</summary>
    private async Task StoreWithFieldAsync()
    {
        foreach (var run in await Runs.Find(_ => true).ToListAsync())
            if (run.Input is GitInputAccepted input)
                await Runs.UpdateOneAsync(
                    item => item.Id == run.Id,
                    Builders<GitReconciliationRun>.Update.Set(
                        item => item.Input,
                        new GitInputAccepted(WithField(input.Snapshot))));
        foreach (var item in await Inventory.Find(item => Fields.Keys.Contains(item.Kind)).ToListAsync())
            await Inventory.UpdateOneAsync(
                managed => managed.Id == item.Id,
                Builders<ManagedDeclaration>.Update
                    .Set(managed => managed.DesiredHash, "old-" + item.DesiredHash)
                    .Set(managed => managed.AppliedHash, "old-" + item.AppliedHash));

        // Those versions pinned the cluster under its technical name. Such pins stay in the database.
        var references = Services.GetRequiredService<IMongoCollection<GitAcceptedReference>>();
        var pinned = await references.Find(item => item.Target.Kind == ClusterReference.Address.Kind).ToListAsync();
        Assert.NotEmpty(pinned);
        foreach (var pin in pinned)
        {
            await references.DeleteOneAsync(item => item.Id == pin.Id);
            await references.InsertOneAsync(
                pin with
                {
                    Id = GitAcceptedReferenceFilters.Key(pin.Source, pin.ConsumerResourceId, "DeploymentTarget", "lab"),
                    Target = new GitResourceIdentity("DeploymentTarget", "lab", pin.Target.ResourceId),
                });
        }
    }

    /// <summary>
    ///     What Kubernetes gets, and every event about a change. The fence only orders transactions, so every run may
    ///     raise it.
    /// </summary>
    private async Task<string> StateAsync() => new BsonArray(
            await Fixture.Database
                .GetCollection<BsonDocument>("ResourceDeployments")
                .Find(FilterDefinition<BsonDocument>.Empty)
                .Project<BsonDocument>(Builders<BsonDocument>.Projection.Exclude("ReferenceFence"))
                .Sort(Builders<BsonDocument>.Sort.Ascending("_id"))
                .ToListAsync()).Add(await BusinessEvents())
        .Add(await Releases())
        .ToJson();

    private static GitPreviewSourceStamp WithField(GitPreviewSourceStamp stamp) => stamp with
    {
        Input = stamp.Input is GitPreviewRepositoryInput input
            ? input with { Snapshot = WithField(input.Snapshot) }
            : throw new InvalidOperationException("The plan has no manifests."),
    };

    private static GitAcceptedSnapshot WithField(GitAcceptedSnapshot snapshot) => snapshot with
    {
        Resources =
        [
            .. snapshot.Resources.Select(item => item with { SpecJson = WithField(item.Kind, item.SpecJson) }),
        ],
    };

    private static ManifestFile WithField(ManifestFile file) => file with
    {
        Content = string.Join(
            "\n---\n",
            file.Content
                .Split("\n---\n")
                .Select(document => Fields.Keys.SingleOrDefault(kind =>
                        document.Contains($"kind: {kind}\n", StringComparison.Ordinal) || document.Contains(
                            $"\"kind\":\"{kind}\",\"metadata\"",
                            StringComparison.Ordinal)) switch
                    {
                        null => document,
                        _ when document.StartsWith('{') => WithFieldInJson(document),
                        _ when document.Contains("placement:\n", StringComparison.Ordinal) => document.Replace(
                            "placement:\n",
                            "placement:\n    deploymentTarget: lab\n",
                            StringComparison.Ordinal),
                        _ => document.Replace(
                            "\nspec:\n",
                            "\nspec:\n  deploymentTarget: lab\n",
                            StringComparison.Ordinal),
                    })),
    };

    private static string WithFieldInJson(string document)
    {
        var node = JsonNode.Parse(document)!;
        node["spec"] = JsonNode.Parse(WithField(node["kind"]!.GetValue<string>(), node["spec"]!.ToJsonString()));
        return node.ToJsonString();
    }

    private static string WithField(string kind, string spec)
    {
        if (!Fields.TryGetValue(kind, out var field))
            return spec;

        var node = JsonNode.Parse(spec)!;
        (field == PlacementField ? node["placement"]! : node)["deploymentTarget"] = "lab";
        return node.ToJsonString();
    }
}
