// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Features.DeploymentTargets.Domain;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Declarations;
using Pole.Features.Functions.Application.Endpoints;
using Pole.Features.Functions.Application.Lifecycle;
using Pole.Features.Functions.Domain;
using Pole.Features.GitOps.Application.Jobs;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.Quotas.Domain;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.Secrets.Domain;
using Pole.Tests.Integration.GitOps;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.WebServices;
using Xunit;

namespace Pole.Tests.Integration.FunctionApps;

[Collection(IntegrationTestCollection.Global3)]
public sealed class FunctionLifecycleTests(
    MongoReplicaSetFixture fixture
) : IsolatedMediatorIntegrationTestBase(fixture)
{
    private LifecycleOwnerAuthority? _authority;
    private LifecycleOwnerAuthority authority => _authority ??= new LifecycleOwnerAuthority(Data.TenantId);
    private IMongoCollection<FunctionApp> Apps => Fixture.Database.GetCollection<FunctionApp>("FunctionApps");

    private IDeclarativeResourceLifecycleProvider Provider =>
        Services.GetServices<IDeclarativeResourceLifecycleProvider>().Single(item => item.Kind == "FunctionApp");

    protected override void ConfigureServices(IServiceCollection services)
    {
        NamedCatalogTestData.ConfigureIsolatedApi(services);
        services.AddSingleton<IGitOpsMutations>(authority);
        services.AddSingleton<IGitLifecyclePlanGuard>(authority);
    }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        Services.ActAs(Data.User);
        await Fixture.PrepareNamedCatalogAsync();
        var profiles = Fixture.Database.GetCollection<ComputeProfile>("ComputeProfiles");
        var compute = await profiles.Find(item => item.Id == TestData.DefaultComputeProfileId).SingleAsync();
        compute = compute with { AllowedResourceTypes = compute.AllowedResourceTypes.Add("pole/function-app") };
        await profiles.ReplaceOneAsync(item => item.Id == compute.Id, compute);
        var targets = Fixture.Database.GetCollection<DeploymentTarget>("DeploymentTargets");
        var target = await targets.Find(item => item.Id == TestData.DefaultDeploymentTargetId).SingleAsync();
        await targets.ReplaceOneAsync(
            item => item.Id == target.Id,
            target with
            {
                WorkloadConfiguration = target.WorkloadConfiguration with
                {
                    NetworkSources = new DeploymentTargetNetworkSources(
                        ImmutableDictionary<string, DeploymentTargetNetworkSource>.Empty.Add(
                            FunctionResourceDeployment.GatewaySourceName,
                            DeploymentTargetCidrNetworkSource.Create("192.0.2.9/32"))),
                },
            });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Consumer_deletion_preserves_git_owned_bindings_and_allows_unowned_bindings(bool gitOwned)
    {
        var current = await CreateApp();
        var group = await DbContext.ResourceGroups.Find(_ => true).SingleAsync();
        var secret = await ConsumerSecretDeletionTestData.InsertAsync(
            Fixture.Database,
            group,
            FunctionResourceDeployment.ResourceType,
            current.Id);
        if (gitOwned)
            authority.Managed.Add(("SecretBinding", secret.Bindings.Single().Id));
        var before = await State();
        var deleted = Assert.IsType<FunctionCommandOutcome>((await Mediator.Send(Data.Deletion(current.Name))).Value);
        if (gitOwned)
        {
            var error = Assert.IsType<FunctionCommandError>(deleted.Value);
            Assert.IsType<FunctionSecretBindingRemovalRequired>(error.Value);
            Assert.Equal(409, FunctionAppHttpMappings.MapCommandError(error).StatusCode);
            Assert.Equal(before, await State());
            var snapshot = await SnapshotAsync(current);
            Assert.IsType<GitLifecycleDependencyRetained>(
                Assert.IsType<DeclarationReadBlocked>((await RemoveAsync(snapshot)).Value).Failure);
            Assert.Equal(before, await State());
        }
        else
        {
            Assert.IsType<FunctionAppSaved>(deleted.Value);
        }

        Assert.Single(
            (await Fixture.Database.GetCollection<Secret>("Secrets").Find(item => item.Id == secret.Id).SingleAsync())
            .Bindings);
    }

    [Fact]
    public async Task Removal_joins_quota_routes_timers_deployment_and_outbox_and_replay_waits_for_cleanup()
    {
        var current = await CreateApp();
        var markReady = Services.GetRequiredService<MarkFunctionRevisionReady>();
        Assert.IsType<FunctionRevisionLifecycleCompleted>(
            (await markReady(current.TenantId, current.Id, current.PendingRevisionId!)).Value);
        Assert.IsType<FunctionRevisionLifecycleCompleted>(
            (await Services.GetRequiredService<PromoteFunctionRevision>()(
                current.TenantId,
                current.Id,
                current.PendingRevisionId!)).Value);
        current = await Load(current.Id);
        Assert.True(
            (await DbContext.FunctionTimerStates.Find(item => item.FunctionAppId == current.Id).SingleAsync()).Enabled);
        var before = await State();
        var snapshot = await SnapshotAsync(current);
        Assert.IsType<GitLifecycleRemovalRequested>((await RemoveAsync(snapshot, commit: false)).Value);
        Assert.Equal(GitLifecycleMutationEffect.Remove, authority.Effect);
        Assert.Equal(before, await State());

        Assert.IsType<GitLifecycleRemovalRequested>((await RemoveAsync(snapshot)).Value);
        Assert.Equal(FunctionAppDesiredState.Deleting, (await Load(current.Id)).DesiredState);
        Assert.Equal(
            FunctionRouteBindingState.Disabled,
            (await DbContext.FunctionRouteBindings.Find(item => item.FunctionAppId == current.Id).SingleAsync()).State);
        var timer = await DbContext.FunctionTimerStates.Find(item => item.FunctionAppId == current.Id).SingleAsync();
        Assert.False(timer.Enabled);
        Assert.Null(timer.Lease);
        Assert.Equal(
            ResourceDeploymentOperation.Delete,
            (await DbContext.ResourceDeployments
                .Find(item => item.Id == current.Placement.ResourceDeploymentId)
                .SingleAsync()).DesiredOperation);
        var after = await State();
        var pending = await SnapshotAsync(current);
        Assert.Equal(GitLifecyclePresence.Deleting, pending.Presence);
        Assert.IsType<GitLifecycleRemovalRequested>((await RemoveAsync(pending)).Value);
        Assert.Equal(after, await State());
    }

    /// <summary>The run repeats its removal after an interruption. By then the approved connection is changed or gone.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repeated_removal_does_not_review_the_connections_again(bool gone)
    {
        var current = await CreateApp();
        var connection = await Fixture.Database.InsertResourceConnectionAsync(
            current.TenantId,
            "reviewed",
            current.Id,
            "source-group",
            ObjectId.GenerateNewId().ToString(),
            "destination-group",
            sourceType: FunctionResourceDeployment.ResourceType.Value);
        var approved = await ReviewedAsync(current);
        authority.Resources =
        [
            new GitLifecycleApprovedResource(
                new GitLifecycleResourceReference(new ResourceAddress("ResourceConnection", "reviewed"), connection.Id),
                GitLifecycleAction.Remove,
                new DeclarationVersionToken(
                [
                    new DeclarationDocumentVersion(
                        ResourceConnectionPlanningVersion.RevisionDocumentId(connection.Id),
                        approved.Revision),
                    new DeclarationDocumentVersion(
                        ResourceConnectionPlanningVersion.ReferenceFenceDocumentId(connection.Id),
                        approved.ReferenceFence),
                ])),
        ];
        Assert.IsType<GitLifecycleRemovalRequested>((await RemoveAsync(await SnapshotAsync(current))).Value);
        // The removal itself changed the connection, so the approved version does not match it any more.
        Assert.NotEqual(approved, await ReviewedAsync(current));
        if (gone)
            await Fixture.Database
                .GetCollection<ResourceConnection>("ResourceConnections")
                .DeleteOneAsync(item => item.Id == connection.Id);
        var before = await State();

        Assert.IsType<GitLifecycleRemovalRequested>((await RemoveAsync(await SnapshotAsync(current))).Value);

        Assert.Equal(before, await State());
    }

    [Fact]
    public async Task Unreviewed_connection_blocks_the_entire_owner_mutation()
    {
        var current = await CreateApp();
        var connection = ResourceConnectionFactory.Create(
            ObjectId.GenerateNewId().ToString(),
            current.TenantId,
            "unreviewed",
            FunctionResourceDeployment.ResourceType,
            current.Id,
            "source-group",
            ResourceTypeId.Create("pole/redis"),
            ObjectId.GenerateNewId().ToString(),
            "destination-group",
            "redis",
            ConnectionTargetSnapshot.Create(
                "target",
                "destination",
                "cell",
                "namespace",
                "redis",
                6379,
                6379,
                new ConnectionSourcePlacement(current.Placement.ResourceDeploymentId, "cell", "namespace")));
        await Fixture.Database.GetCollection<ResourceConnection>("ResourceConnections").InsertOneAsync(connection);
        var before = await State();
        var snapshot = await SnapshotAsync(current);
        var outcome = await RemoveAsync(snapshot);
        Assert.IsType<GitLifecycleDependencyRetained>(Assert.IsType<DeclarationReadBlocked>(outcome.Value).Failure);
        Assert.Equal(before, await State());
    }

    [Theory]
    [InlineData("configuration")]
    [InlineData("placement")]
    public async Task Changed_managed_fields_without_revision_invalidate_approval(string field)
    {
        var current = await CreateApp();
        var snapshot = await SnapshotAsync(current);
        if (field == "configuration")
        {
            var revision = await DbContext.FunctionRevisions
                .Find(item => item.FunctionAppId == current.Id)
                .SingleAsync();
            await DbContext.FunctionRevisions.ReplaceOneAsync(
                item => item.Id == revision.Id,
                revision with
                {
                    Spec = revision.Spec with
                    {
                        Configuration = revision.Spec.Configuration with
                        {
                            EnvironmentVariables = ImmutableDictionary<string, string>.Empty.Add("CHANGED", "value"),
                        },
                    },
                });
        }
        else
        {
            var placement = await DbContext.ResourceDeployments
                .Find(item => item.ResourceId == current.Id)
                .SingleAsync();
            await DbContext.ResourceDeployments.UpdateOneAsync(
                item => item.Id == placement.Id,
                Builders<ResourceDeployment>.Update.Set(
                    item => item.ResolvedPlacement.Compute.Limits,
                    placement.ResolvedPlacement.Compute.Limits with { CpuMillis = 9999 }));
        }

        Assert.IsType<DeclarationPreconditionsChanged>((await RemoveAsync(snapshot)).Value);
        Assert.Equal(FunctionAppDesiredState.Enabled, (await Load(current.Id)).DesiredState);
    }

    [Fact]
    public async Task Read_is_tenant_and_id_exact_and_never_rebinds_a_reused_name()
    {
        var current = await CreateApp();
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        Assert.IsType<GitLifecycleResourceAbsent>(
            (await Provider.ReadLifecycleAsync(
                new ReadLifecycleResourceRequest(
                    ObjectId.GenerateNewId().ToString(),
                    new GitLifecycleResourceReference(new ResourceAddress("FunctionApp", current.Name), current.Id)),
                session,
                default)).Value);
        Assert.IsType<GitLifecycleResourceAbsent>(
            (await Provider.ReadLifecycleAsync(
                new ReadLifecycleResourceRequest(
                    current.TenantId,
                    new GitLifecycleResourceReference(
                        new ResourceAddress("FunctionApp", current.Name),
                        ObjectId.GenerateNewId().ToString())),
                session,
                default)).Value);
        await session.AbortTransactionAsync();
    }

    [Fact]
    public async Task Preview_preserves_artifact_credentials_trigger_ids_and_business_revision()
    {
        var current = await CreateApp();
        var revision = await DbContext.FunctionRevisions.Find(item => item.FunctionAppId == current.Id).SingleAsync();
        await DbContext.FunctionRevisions.ReplaceOneAsync(
            item => item.Id == revision.Id,
            revision with
            {
                Spec = revision.Spec with
                {
                    Image = revision.Spec.Image with
                    {
                        Digest = "sha256:server-owned", PullSecretName = "server-owned",
                    },
                },
            });
        var before = await State();
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        var preview = Assert.IsType<GitLifecycleAdoptionPreview>(
            (await Assert.IsAssignableFrom<IDeclarativeAdoptionPreviewProvider>(Provider)
                .PreviewAdoptionAsync(
                    new PreviewLifecycleAdoptionRequest(
                        current.TenantId,
                        Declaration(current),
                        current.Id,
                        [
                            new GitPreviewResolvedReference(
                                new ResourceAddress("ResourceGroup", "alpha"),
                                current.ResourceGroupId),
                        ]),
                    session,
                    default)).Value);
        Assert.Equal(current.Id, preview.Current.ResourceId);
        Assert.True(JsonElement.DeepEquals(preview.Current.Projection.Identity, preview.Desired.Identity));
        Assert.True(JsonElement.DeepEquals(preview.Current.Projection.Configuration, preview.Desired.Configuration));
        Assert.DoesNotContain("server-owned", preview.Desired.Configuration.GetRawText());
        Assert.All(preview.ResolvedReferences, item => Assert.NotNull(item.Version));
        await session.CommitTransactionAsync();
        Assert.Equal(before, await State());
    }

    [Fact]
    public async Task Reverse_dependencies_include_current_identity_and_reject_changed_complete_set()
    {
        var current = await CreateApp();
        var dependencies = Assert.IsAssignableFrom<IDeclarativeLifecycleDependencyProvider>(Provider);
        var group = new GitLifecycleResourceReference(
            new ResourceAddress("ResourceGroup", "alpha"),
            current.ResourceGroupId);
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        var found = await dependencies.ReadDependenciesAsync(
            new ReadLifecycleDependenciesRequest(current.TenantId, group),
            session,
            default);
        Assert.Equal(current.Id, Assert.Single(found).Dependent.ResourceId);
        Assert.Empty(
            await dependencies.ReadDependenciesAsync(
                new ReadLifecycleDependenciesRequest(ObjectId.GenerateNewId().ToString(), group),
                session,
                default));
        Assert.IsType<DeclarationPreconditionsChanged>(
            (await dependencies.FenceDependenciesAsync(
                new FenceLifecycleDependenciesRequest(current.TenantId, group, []),
                session,
                default)).Value);
        Assert.IsType<DeclarationFenced>(
            (await dependencies.FenceDependenciesAsync(
                new FenceLifecycleDependenciesRequest(current.TenantId, group, found),
                session,
                default)).Value);
        await session.AbortTransactionAsync();
    }

    [Theory]
    [InlineData("generation")]
    [InlineData("resource-revision")]
    [InlineData("managed-configuration")]
    public async Task Deleting_intent_ignores_runtime_progress_but_rejects_changed_configuration(string changed)
    {
        var current = await CreateApp();
        var active = await SnapshotAsync(current);
        Assert.IsType<GitLifecycleRemovalRequested>((await RemoveAsync(active)).Value);
        var deleting = await SnapshotAsync(current);
        var placement = await DbContext.ResourceDeployments.Find(item => item.ResourceId == current.Id).SingleAsync();
        var at = placement.UpdatedAtUtc.AddSeconds(1);
        var claim = ObjectId.GenerateNewId().ToString();
        var started = placement.Start(
            placement.DesiredGeneration,
            ResourceDeploymentOperation.Delete,
            claim,
            at,
            at.AddMinutes(1));
        await DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == placement.Id, started);
        Assert.Equal(deleting.Version.Documents, (await SnapshotAsync(current)).Version.Documents);
        var completed = started.Complete(
            started.DesiredGeneration,
            ResourceDeploymentOperation.Delete,
            claim,
            [],
            at.AddSeconds(1));
        await DbContext.ResourceDeployments.ReplaceOneAsync(item => item.Id == placement.Id, completed);
        Assert.Equal(deleting.Version.Documents, (await SnapshotAsync(current)).Version.Documents);
        Assert.IsType<GitLifecycleRemovalRequested>((await RemoveAsync(deleting)).Value);
        var update = changed switch
        {
            "generation" => Builders<ResourceDeployment>.Update.Inc(item => item.DesiredGeneration, 1),
            "resource-revision" => Builders<ResourceDeployment>.Update.Inc(item => item.ResourceRevision, 1),
            _ => Builders<ResourceDeployment>.Update.Set(
                item => item.ResolvedPlacement.Compute.Limits,
                completed.ResolvedPlacement.Compute.Limits with { CpuMillis = 9999 }),
        };
        await DbContext.ResourceDeployments.UpdateOneAsync(item => item.Id == placement.Id, update);
        Assert.IsType<DeclarationPreconditionsChanged>((await RemoveAsync(deleting)).Value);
    }

    /// <summary>Removes as the lifecycle executor does: the command joins a transaction that somebody else commits.</summary>
    private Task<RemoveLifecycleResourceOutcome>
        RemoveAsync(GitLifecycleResourceSnapshot expected, bool commit = true) => Services
        .GetRequiredService<MongoRunTransaction>()
        .InvokeOutcomeAsync<RemoveLifecycleResourceOutcome>(async (transaction, ct) =>
        {
            await using var scope = Services.GetRequiredService<GitActorScopes>()
                .Create(new GitRemovalActor(authority.Authority, expected.Resource), transaction.AllowJoin());
            var outcome = await scope.ServiceProvider
                .GetServices<IDeclarativeResourceLifecycleProvider>()
                .Single(item => item.Kind == "FunctionApp")
                .RemoveAsync(
                    new RemoveLifecycleResourceRequest(authority.Authority, expected.Resource, expected.Version),
                    transaction.Session,
                    ct);
            return commit && outcome is GitLifecycleRemovalRequested
                ? transaction.Commit(outcome)
                : transaction.Abort(outcome);
        });

    private async Task<ResourceConnectionPlanningVersion> ReviewedAsync(FunctionApp current)
    {
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        return Assert.Single(
            await Services.GetRequiredService<LoadResourceConnectionCascadePlanning>()(
                new LoadResourceConnectionCascadePlanningRequest(
                    current.TenantId,
                    FunctionResourceDeployment.ResourceType,
                    current.Id),
                session,
                default));
    }

    private async Task<GitLifecycleResourceSnapshot> SnapshotAsync(FunctionApp current)
    {
        using var session = await Fixture.Client.StartSessionAsync();
        session.StartTransaction();
        var snapshot = await Snapshot(current, session);
        await session.CommitTransactionAsync();
        return snapshot;
    }

    private async Task<FunctionApp> CreateApp()
    {
        var group = await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup());
        var result = (await Mediator.Send(
            new CreateFunctionApp(
                Data.TenantId,
                "reviewed-functions",
                "reviewed-functions",
                group.Name,
                Revision(),
                []))).RequireCreated();
        return await Load(result.FunctionAppId);
    }

    private Task<FunctionApp> Load(string id) => Apps.Find(item => item.Id == id).SingleAsync();

    private async Task<GitLifecycleResourceSnapshot> Snapshot(FunctionApp current, IClientSessionHandle session) =>
        Assert.IsType<GitLifecycleResourceSnapshot>(
            (await Provider.ReadLifecycleAsync(
                new ReadLifecycleResourceRequest(
                    current.TenantId,
                    new GitLifecycleResourceReference(
                        new ResourceAddress("FunctionApp", current.NormalizedName),
                        current.Id)),
                session,
                default)).Value);

    private async Task<string> State()
    {
        var quota = Services.GetRequiredService<IMongoCollection<TenantQuotaUsage>>()
            .CollectionNamespace.CollectionName;
        string[] names =
        [
            "FunctionApps", "FunctionRevisions", "FunctionRouteBindings", "FunctionTimerStates",
            "ResourceDeployments", "ResourceConnections", quota, "OutboxMessages",
        ];
        var result = new List<string>();
        foreach (var name in names)
        {
            var documents = await Fixture.Database
                .GetCollection<BsonDocument>(name)
                .Find(_ => true)
                .Sort(new BsonDocument("_id", 1))
                .ToListAsync();
            result.AddRange(documents.Select(item => item.ToJson()));
        }

        return string.Join("\n", result);
    }

    private static FunctionAppSpec Revision() => new(
        new FunctionImageRequest("registry.example", "team/functions", "v1"),
        new FunctionAppConfiguration(
            ImmutableDictionary<string, string>.Empty,
            ImmutableDictionary<string, FunctionSecretKey>.Empty),
        new FunctionResources(new FunctionResourceValues(100, 128), new FunctionResourceValues(500, 512)),
        new FunctionScalingPolicy(0, 5, 4, 8, 60, 30),
        [
            new FunctionHandlerRequest(
                "cleanup",
                1,
                new TimerFunctionTriggerRequest(
                    "*/5 * * * *",
                    TimerConcurrencyPolicy.Forbid,
                    TimerMisfirePolicy.FireOnce,
                    new FunctionRetryPolicy(3, [5, 30]))),
        ]);

    private static CompiledDeclaration Declaration(FunctionApp current)
    {
        var revision = Revision();
        var spec = new FunctionDeclaration
        {
            ResourceGroup = "alpha",
            FunctionRoute = current.FunctionRoute,
            Placement = new FunctionDeclarationPlacement("small", null),
            Image = new FunctionDeclarationImage("registry.example", "team/functions", "v1"),
            Resources = revision.Resources,
            Scaling = revision.Scaling,
            Handlers =
            [
                new FunctionDeclarationHandler(
                    "cleanup",
                    1,
                    new FunctionDeclarationTimerTrigger(
                        "*/5 * * * *",
                        TimerConcurrencyPolicy.Forbid,
                        TimerMisfirePolicy.FireOnce,
                        new FunctionRetryPolicy(3, [5, 30]))),
            ],
        };
        var options = new JsonSerializerOptions(DeclarationJson.Options)
        {
            Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
        };
        return new CompiledDeclaration(
            new ResourceAddress("FunctionApp", current.NormalizedName),
            JsonSerializer.SerializeToElement(spec, options),
            "desired",
            [],
            "function.yaml",
            1);
    }
}
