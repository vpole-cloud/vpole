// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.Postgres.Contracts;
using Pole.Features.Postgres.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Domain;
using Pole.Features.SeaweedFS.Application.Commands;
using Pole.Features.SeaweedFS.Domain;
using Pole.Mediator;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>What the commands refuse, and which PostgreSQL cluster they write for a user and for Git.</summary>
[Collection(IntegrationTestCollection.Global4)]
public sealed class SeaweedFSCommandTests(
    MongoReplicaSetFixture fixture
) : SeaweedFSCommandTestBase(fixture)
{
    private const string PostgresWrite = "pole/postgres.write";

    private readonly Interruption _interruption = new();
    private int _reads;

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        // Registered last, so it runs after the authorization and before the handler.
        services.AddSingleton(_interruption);
        services.AddScoped(typeof(IPipelineBehavior<,>), typeof(InterruptionBehavior<,>));

        var load = services.Last(item => item.ServiceType == typeof(LoadResourceDeploymentPlanningSnapshot))
            .ImplementationFactory!;
        services.AddScoped<LoadResourceDeploymentPlanningSnapshot>(provider => async (request, session, ct) =>
        {
            var read = await ((LoadResourceDeploymentPlanningSnapshot)load(provider))(request, session, ct);
            if (_interruption.AfterPlacementRead is { } interrupt)
                await interrupt(++_reads);
            return read;
        });
    }

    /// <summary>The name moves to a cluster of another group between the check of the role and the handler.</summary>
    [Fact]
    public async Task A_user_claims_the_cluster_that_was_authorized_and_not_the_one_that_has_its_name_now()
    {
        await ApplyGroupsAsync();
        var authorized = await SeedMetadataClusterAsync(Metadata);
        _interruption.AfterAuthorization = request =>
            request is CreateSeaweedFS ? MoveNameAsync(authorized) : Task.CompletedTask;

        Saved(await SendAsync(Creation(SeaweedFSMode.Replicated, Metadata)));

        await AssertUsesAsync(authorized.Id, Requested);
    }

    [Fact]
    public async Task A_user_is_refused_when_the_authorized_cluster_is_gone_although_another_has_its_name()
    {
        await ApplyGroupsAsync();
        var authorized = await SeedMetadataClusterAsync(Metadata);
        _interruption.AfterAuthorization = async request =>
        {
            if (request is not CreateSeaweedFS)
                return;
            await MoveNameAsync(authorized);
            await Clusters.DeleteOneAsync(item => item.Id == authorized.Id);
        };
        var before = await CountsAsync();

        Assert.IsType<PostgresManagedDatabaseUnavailable>(
            Refused(await SendAsync(Creation(SeaweedFSMode.Replicated, Metadata))));

        Assert.Empty(await SeaweedFSInstances.Find(FilterDefinition<SeaweedFSService>.Empty).ToListAsync());
        Assert.Empty(await ClaimedClustersAsync());
        // The successor brought a placement of its own.
        before[1]++;
        Assert.Equal(before, await CountsAsync());
    }

    /// <summary>
    ///     Git has no role to check, so its command claims the ID of the accepted plan. The name moves before the instance
    ///     is prepared or before its database is claimed.
    /// </summary>
    [Theory]
    [InlineData(typeof(PrepareSeaweedFS))]
    [InlineData(typeof(ConfigureSeaweedFS))]
    public async Task Git_claims_the_cluster_of_its_accepted_plan_after_the_name_moved(Type command)
    {
        await ApplyGroupsAsync();
        var accepted = await SeedMetadataClusterAsync(Metadata);
        var moved = false;
        _interruption.AfterAuthorization = async request =>
        {
            if (moved || request.GetType() != command)
                return;
            moved = true;
            await MoveNameAsync(accepted);
        };

        var result = await Apply(Declaration(SeaweedFSMode.Replicated, Metadata));

        Assert.True(moved);
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, result.Status);
        await AssertUsesAsync(accepted.Id, Declared);
    }

    [Fact]
    public async Task An_automation_actor_is_refused_when_its_plan_accepted_no_cluster()
    {
        await ApplyGroupsAsync();
        var cluster = await SeedMetadataClusterAsync(Metadata);
        var prepare = await PreparationAsync(cluster.Id);
        var expected = new SeaweedFSReferenceUnavailable(SeaweedFSReference.MetadataPostgres, Metadata);

        Assert.Equal(
            expected,
            Refused(
                await SendAsync(
                    prepare with { Accepted = prepare.Accepted with { MetadataPostgresId = null } },
                    new Automation())));
        await AssertNoInstanceAsync();

        Saved(await SendAsync(prepare));
        var before = await CountsAsync();
        Assert.Equal(
            expected,
            Refused(await SendAsync(Configuration(new(prepare.Accepted.SeaweedFSId)), new Automation())));
        Assert.IsType<SeaweedFSFixedFieldChanged>(
            Refused(await SendAsync(Configuration(new(prepare.Accepted.SeaweedFSId, Id())), new Automation())));

        Assert.Equal(before, await CountsAsync());
        Assert.Empty(await ClaimedClustersAsync());
    }

    [Fact]
    public async Task A_user_cannot_replace_the_authorized_group_and_cluster_with_accepted_IDs()
    {
        await ApplyGroupsAsync();
        var cluster = await SeedMetadataClusterAsync(Metadata);
        var prepare = await PreparationAsync(cluster.Id);
        var group = prepare.Accepted.ResourceGroupId;

        Saved(
            await SendAsync(
                prepare with
                {
                    Accepted = prepare.Accepted with { ResourceGroupId = Id(), MetadataPostgresId = Id() },
                }));

        var instance = await InstanceAsync(Requested);
        Assert.Equal(group, instance.ResourceGroupId);
        Assert.Equal(cluster.Id, Assert.IsType<ExistingPostgresSeaweedFSMetadata>(instance.Spec.Metadata).PostgresId);
    }

    /// <summary>The claim writes the cluster, so an activation must name it and pass its check.</summary>
    [Fact]
    public async Task A_user_activates_a_prepared_instance_only_when_the_command_names_its_cluster()
    {
        await ApplyGroupsAsync();
        var cluster = await SeedMetadataClusterAsync(Metadata);
        Saved(await SendAsync(await PreparationAsync(cluster.Id)));

        Assert.IsType<SeaweedFSFixedFieldChanged>(
            Refused(await SendAsync(new ConfigureSeaweedFS(Data.TenantId, Requested, ["changed"]))));
        Assert.IsType<PreparedSeaweedFSLifecycle>((await InstanceAsync(Requested)).Lifecycle);
        Assert.Empty(await ClaimedClustersAsync());

        Saved(await SendAsync(Configuration()));
        await AssertUsesAsync(cluster.Id, Requested);

        // An active instance has its database, so its tags change without the cluster.
        Saved(await SendAsync(new ConfigureSeaweedFS(Data.TenantId, Requested, ["changed"])));
        await AssertUsesAsync(cluster.Id, Requested);
    }

    [Fact]
    public async Task Creation_uses_the_isolation_scope_that_the_user_names()
    {
        ManifestFile[] files =
        [
            new(
                "groups.yaml",
                """
                apiVersion: pole.io/v1alpha1
                kind: ResourceGroup
                metadata: {name: objects}
                spec: {description: Object storage}
                ---
                apiVersion: pole.io/v1alpha1
                kind: IsolationScope
                metadata: {name: private}
                spec: {resourceGroup: objects}
                """),
        ];
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        var group = await GroupAsync();
        var command = Creation();

        Saved(await SendAsync(command with { Placement = command.Placement! with { IsolationScope = "private" } }));

        var instance = await InstanceAsync(Requested);
        var placement = await DbContext.ResourceDeployments.Find(item => item.ResourceId == instance.Id).SingleAsync();
        var scope = await DbContext.IsolationScopes.Find(item => item.Id == placement.IsolationScopeId).SingleAsync();
        Assert.Equal((group.Id, "private"), (scope.ResourceGroupId, scope.Name));
        Assert.NotEqual(group.DefaultIsolationScopeId, scope.Id);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("Not a name")]
    public async Task Creation_names_the_reference_that_does_not_exist(string name)
    {
        await ApplyGroupsAsync();
        var command = Creation();
        foreach (var (reference, refused) in new[]
                 {
                     (SeaweedFSReference.IsolationScope,
                         command with { Placement = new SeaweedFSPlacementSpec(IsolationScope: name) }),
                     (SeaweedFSReference.DeploymentTarget,
                         command with { Placement = new SeaweedFSPlacementSpec(DeploymentTarget: name) }),
                     (SeaweedFSReference.ComputeProfile,
                         command with { Placement = new SeaweedFSPlacementSpec(ComputeProfile: name) }),
                     (SeaweedFSReference.StorageProfile,
                         command with { Storage = new SeaweedFSStorageSpec(10, name) }),
                 })
            Assert.Equal(new SeaweedFSReferenceUnavailable(reference, name), Refused(await SendAsync(refused)));

        await AssertNoInstanceAsync();
    }

    /// <summary>Another instance takes the name between the check of the role and the handler.</summary>
    [Theory]
    [InlineData(typeof(ConfigureSeaweedFS))]
    [InlineData(typeof(RestoreSeaweedFS))]
    [InlineData(typeof(DeleteSeaweedFS))]
    public async Task A_command_does_not_reach_the_instance_that_took_the_name(Type command)
    {
        await ApplyGroupsAsync();
        Saved(await SendAsync(Creation()));
        var original = await StartStateAsync(command);
        var successor = original with { Id = Id() };
        _interruption.AfterAuthorization = async _ =>
        {
            await SeaweedFSInstances.DeleteOneAsync(item => item.Id == original.Id);
            await SeaweedFSInstances.InsertOneAsync(successor);
            await DbContext.ResourceDeployments.UpdateOneAsync(
                item => item.ResourceId == original.Id,
                Builders<ResourceDeployment>.Update.Set(item => item.ResourceId, successor.Id));
        };

        Assert.IsType<SeaweedFSNameNotFound>(
            Refused(await SendAsync(Command(command))));

        var current = await InstanceAsync(Requested);
        Assert.Equal((successor.Id, original.Revision), (current.Id, current.Revision));
        Assert.Equal(original.Lifecycle.GetType(), current.Lifecycle.GetType());
        Assert.DoesNotContain("changed", current.Tags);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(TenantRole.Viewer)]
    [InlineData(TenantRole.Member)]
    [InlineData(TenantRole.Admin)]
    public async Task The_role_in_the_group_of_the_cluster_decides(TenantRole? role)
    {
        await ApplyGroupsAsync();
        var cluster = await SeedMetadataClusterAsync(Metadata);
        var roles = new Dictionary<string, TenantRole> { [(await GroupAsync()).Id] = TenantRole.Admin };
        if (role is { } assigned)
            roles[cluster.ResourceGroupId] = assigned;
        var user = new ResourceGroupRoles(roles);

        var result = await SendAsync(Creation(SeaweedFSMode.Replicated, Metadata), user);

        if (role is TenantRole.Member or TenantRole.Admin)
        {
            Saved(result);
            await AssertUsesAsync(cluster.Id, Requested);
            return;
        }

        var rejection = Assert.IsType<PipelineRejected>(result.Value).Reason;
        if (role is TenantRole.Viewer)
        {
            Assert.Equal(PostgresWrite, Assert.IsType<TenantPermissionRequired>(rejection).Permission);
        }
        else
        {
            var missing = await SendAsync(Creation(SeaweedFSMode.Replicated, "missing"), user);
            Assert.Equal(
                Assert.IsType<TenantResourceNotFound>(rejection).Problem,
                Assert.IsType<TenantResourceNotFound>(Assert.IsType<PipelineRejected>(missing.Value).Reason).Problem);
        }

        await AssertNoInstanceAsync();
    }

    [Fact]
    public async Task Existing_metadata_needs_a_replicated_instance()
    {
        await ApplyGroupsAsync();
        await SeedMetadataClusterAsync(Metadata);

        var result = await SendAsync(Creation(metadata: Metadata));

        var invalid = Assert.IsType<RequestValidationRejected>(Assert.IsType<PipelineRejected>(result.Value).Reason);
        Assert.Contains(nameof(CreateSeaweedFS.MetadataPostgres), invalid.Errors.Keys);
        await AssertNoInstanceAsync();
    }

    [Fact]
    public async Task A_change_is_refused_for_a_stale_version_a_Git_owned_instance_and_a_deleted_one()
    {
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(Declaration())).Status);
        Saved(await SendAsync(Creation()));
        var instance = await InstanceAsync(Requested);
        var change = new ConfigureSeaweedFS(Data.TenantId, Requested, ["changed"]);
        var before = await CountsAsync();

        Assert.IsType<SeaweedFSRevisionChanged>(
            Refused(await SendAsync(change with { ExpectedVersions = [new(instance.Id, instance.Revision - 1)] })));
        // The version of an instance that had the name before does not match either.
        Assert.IsType<SeaweedFSRevisionChanged>(
            Refused(await SendAsync(change with { ExpectedVersions = [new(Id(), instance.Revision)] })));
        Assert.IsType<SeaweedFSGitOwnedConfiguration>(Refused(await SendAsync(change with { Name = Declared })));
        await SeaweedFSInstances.ReplaceOneAsync(
            item => item.Id == instance.Id,
            instance.BeginDeletion(DateTime.UtcNow, TimeSpan.FromDays(1)));
        Assert.IsType<SeaweedFSUpdateUnavailable>(Refused(await SendAsync(change)));

        Assert.Equal(before, await CountsAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_change_accepts_a_placement_that_the_reconciler_moved_after_its_read(bool conditional)
    {
        await ApplyGroupsAsync();
        Saved(await SendAsync(Creation()));
        var instance = await InstanceAsync(Requested);
        _interruption.AfterPlacementRead = read => read == 1 ? AdvancePlacementAsync() : Task.CompletedTask;

        Saved(
            await SendAsync(
                new ConfigureSeaweedFS(
                    Data.TenantId,
                    Requested,
                    ["changed"],
                    ExpectedVersions: conditional ? [new(instance.Id, instance.Revision)] : null)));

        Assert.Equal(2, _reads);
        Assert.Equal(instance.Revision + 1, (await InstanceAsync(Requested)).Revision);
    }

    [Theory]
    [InlineData(typeof(RestoreSeaweedFS), typeof(ActiveSeaweedFSLifecycle))]
    [InlineData(typeof(DeleteSeaweedFS), typeof(DeletingSeaweedFSLifecycle))]
    public async Task A_restore_and_a_deletion_accept_a_placement_that_the_reconciler_moved_after_their_read(
        Type command,
        Type lifecycle)
    {
        await ApplyGroupsAsync();
        Saved(await SendAsync(Creation()));
        var original = await StartStateAsync(command);
        var before = await CountsAsync();
        _interruption.AfterPlacementRead = read => read == 1 ? AdvancePlacementAsync() : Task.CompletedTask;

        Saved(await SendAsync(Command(command, original)));

        Assert.Equal(2, _reads);
        var changed = await InstanceAsync(Requested);
        Assert.IsType(lifecycle, changed.Lifecycle);
        Assert.Equal(original.Revision + 1, changed.Revision);
        // One event and one audit record.
        before[2]++;
        before[3]++;
        Assert.Equal(before, await CountsAsync());
    }

    [Theory]
    [InlineData(typeof(RestoreSeaweedFS), false)]
    [InlineData(typeof(RestoreSeaweedFS), true)]
    [InlineData(typeof(DeleteSeaweedFS), false)]
    [InlineData(typeof(DeleteSeaweedFS), true)]
    public async Task A_restore_or_a_deletion_that_keeps_losing_the_race_writes_nothing(Type command, bool changedByUser)
    {
        await ApplyGroupsAsync();
        Saved(await SendAsync(Creation()));
        var original = await StartStateAsync(command);
        var before = await CountsAsync();
        _interruption.AfterPlacementRead = read => changedByUser && read == 2
            // Somebody else changes the instance during the second attempt.
            ? SeaweedFSInstances.UpdateOneAsync(
                item => item.Id == original.Id,
                Builders<SeaweedFSService>.Update.Inc(item => item.Revision, 1))
            : AdvancePlacementAsync();

        var refused = Refused(await SendAsync(Command(command, original)));

        if (changedByUser)
            Assert.IsType<SeaweedFSRevisionChanged>(refused);
        else
            Assert.IsType<ResourceDeploymentChanged>(Assert.IsType<ResourceDeploymentMutationError>(refused).Value);
        Assert.Equal(changedByUser ? 2 : 3, _reads);
        Assert.Equal(original.Lifecycle.GetType(), (await InstanceAsync(Requested)).Lifecycle.GetType());
        Assert.Equal(before, await CountsAsync());
    }

    [Theory]
    [InlineData(typeof(ConfigureSeaweedFS))]
    [InlineData(typeof(RestoreSeaweedFS))]
    [InlineData(typeof(DeleteSeaweedFS))]
    public async Task A_command_needs_the_placement_of_the_instance(Type command)
    {
        await ApplyGroupsAsync();
        Saved(await SendAsync(Creation()));
        var original = await StartStateAsync(command);
        await DbContext.ResourceDeployments.DeleteOneAsync(item => item.ResourceId == original.Id);
        var before = await CountsAsync();

        var refused = Refused(await SendAsync(Command(command)));

        Assert.IsType<ResourceDeploymentPlacementUnavailable>(
            Assert.IsType<ResourceDeploymentMutationError>(refused).Value);
        Assert.Equal(original.Revision, (await InstanceAsync(Requested)).Revision);
        Assert.Equal(before, await CountsAsync());
    }

    [Fact]
    public async Task Only_a_user_restores_and_only_an_instance_that_Git_does_not_own()
    {
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(Declaration())).Status);
        var owned = await DeletingAsync(Declared);
        var before = await CountsAsync();
        var command = new RestoreSeaweedFS(Data.TenantId, Declared);

        Assert.IsType<SeaweedFSGitOwnedConfiguration>(Refused(await SendAsync(command)));
        Assert.IsType<UserActorRequired>(
            Assert.IsType<PipelineRejected>((await SendAsync(command, new Automation())).Value).Reason);

        Assert.Equal(owned.Revision, (await InstanceAsync(Declared)).Revision);
        Assert.Equal(before, await CountsAsync());
    }

    [Fact]
    public async Task A_deletion_is_refused_for_a_Git_owned_instance_and_writes_nothing()
    {
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(Declaration())).Status);
        var owned = await InstanceAsync(Declared);
        var before = await CountsAsync();

        Assert.IsType<SeaweedFSGitOwnedConfiguration>(
            Refused(await SendAsync(new DeleteSeaweedFS(Data.TenantId, Declared))));

        Assert.Equal(owned.Revision, (await InstanceAsync(Declared)).Revision);
        Assert.Equal(before, await CountsAsync());
    }

    [Fact]
    public async Task Saving_the_same_tags_is_refused_for_a_Git_owned_instance_as_every_other_change()
    {
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(Declaration())).Status);
        var owned = await InstanceAsync(Declared);

        Assert.IsType<SeaweedFSGitOwnedConfiguration>(
            Refused(await SendAsync(new ConfigureSeaweedFS(Data.TenantId, Declared, owned.Tags))));
    }

    [Fact]
    public async Task A_change_stops_after_its_last_attempt_and_writes_nothing()
    {
        await ApplyGroupsAsync();
        Saved(await SendAsync(Creation()));
        var before = await CountsAsync();
        _interruption.AfterPlacementRead = _ => AdvancePlacementAsync();

        var refused = Refused(await SendAsync(new ConfigureSeaweedFS(Data.TenantId, Requested, ["changed"])));

        Assert.IsType<ResourceDeploymentChanged>(Assert.IsType<ResourceDeploymentMutationError>(refused).Value);
        Assert.Equal(3, _reads);
        Assert.Equal(before, await CountsAsync());
    }

    [Fact]
    public async Task A_repeated_attempt_refuses_a_version_that_the_client_did_not_send()
    {
        await ApplyGroupsAsync();
        Saved(await SendAsync(Creation()));
        var instance = await InstanceAsync(Requested);
        var before = await CountsAsync();
        _interruption.AfterPlacementRead = read => read == 1
            ? AdvancePlacementAsync()
            // Somebody else changes the instance during the second attempt.
            : SeaweedFSInstances.UpdateOneAsync(
                item => item.Id == instance.Id,
                Builders<SeaweedFSService>.Update.Inc(item => item.Revision, 1));

        Assert.IsType<SeaweedFSRevisionChanged>(
            Refused(
                await SendAsync(
                    new ConfigureSeaweedFS(
                        Data.TenantId,
                        Requested,
                        ["changed"],
                        ExpectedVersions: [new(instance.Id, instance.Revision)]))));

        Assert.Equal(2, _reads);
        Assert.Equal(before, await CountsAsync());
    }

    private IMongoCollection<PostgresCluster> Clusters => Fixture.Database.PostgresClusters();

    /// <summary>Gives the name to a new, equally suitable cluster in another group.</summary>
    private async Task MoveNameAsync(PostgresCluster cluster)
    {
        await Clusters.UpdateOneAsync(
            item => item.Id == cluster.Id,
            Builders<PostgresCluster>.Update.Set("Name", "renamed"));
        await SeedMetadataClusterAsync(cluster.Name, groupName: "successor");
    }

    private async Task AssertUsesAsync(string clusterId, string name)
    {
        var instance = await InstanceAsync(name);
        Assert.IsType<ActiveSeaweedFSLifecycle>(instance.Lifecycle);
        Assert.Equal(clusterId, Assert.IsType<ExistingPostgresSeaweedFSMetadata>(instance.Spec.Metadata).PostgresId);
        Assert.Equal([clusterId], await ClaimedClustersAsync());
    }

    private async Task AssertNoInstanceAsync()
    {
        Assert.Equal(0, await SeaweedFSInstances.CountDocumentsAsync(FilterDefinition<SeaweedFSService>.Empty));
        Assert.Empty(await ClaimedClustersAsync());
    }

    private Task<ResourceGroup> GroupAsync() => DbContext.ResourceGroups.Find(item => item.Name == "objects").SingleAsync();

    private async Task<PrepareSeaweedFS> PreparationAsync(string clusterId)
    {
        var group = await GroupAsync();
        return new PrepareSeaweedFS(
            Data.TenantId,
            Requested,
            group.Name,
            SeaweedFSMode.Replicated,
            10,
            ["production"],
            new AcceptedSeaweedFSReferences(
                Id(),
                group.Id,
                group.DefaultIsolationScopeId,
                TestData.DefaultDeploymentTargetId,
                TestData.DefaultComputeProfileId,
                NamedCatalogTestData.SeaweedFSStorageProfileId,
                clusterId),
            Metadata);
    }

    private ConfigureSeaweedFS Configuration(AcceptedSeaweedFSConfiguration? accepted = null) =>
        new(Data.TenantId, Requested, ["production"], Metadata, Accepted: accepted);

    private IMediatorRequest<SeaweedFSCommandOutcome> Command(Type command, SeaweedFSService? expected = null)
    {
        ImmutableHashSet<ResourceVersion>? versions =
            expected is null ? null : [new ResourceVersion(expected.Id, expected.Revision)];
        return command.Name switch
        {
            nameof(ConfigureSeaweedFS) =>
                new ConfigureSeaweedFS(Data.TenantId, Requested, ["changed"], ExpectedVersions: versions),
            nameof(RestoreSeaweedFS) => new RestoreSeaweedFS(Data.TenantId, Requested, versions),
            nameof(DeleteSeaweedFS) => new DeleteSeaweedFS(Data.TenantId, Requested, versions),
            _ => throw new ArgumentOutOfRangeException(nameof(command)),
        };
    }

    /// <summary>A restore starts from a deleted instance, and every other command from an active one.</summary>
    private Task<SeaweedFSService> StartStateAsync(Type command) =>
        command == typeof(RestoreSeaweedFS) ? DeletingAsync() : InstanceAsync(Requested);

    private async Task<SeaweedFSService> DeletingAsync(string name = Requested)
    {
        var instance = await InstanceAsync(name);
        var deleting = instance.BeginDeletion(DateTime.UtcNow, TimeSpan.FromDays(1));
        await SeaweedFSInstances.ReplaceOneAsync(item => item.Id == instance.Id, deleting);
        return deleting;
    }

    /// <summary>The reconciler advances the revision of a placement on its own.</summary>
    private Task AdvancePlacementAsync() => DbContext.ResourceDeployments.UpdateManyAsync(
        FilterDefinition<ResourceDeployment>.Empty,
        Builders<ResourceDeployment>.Update.Inc(item => item.Revision, 1));

    /// <summary>Work without a user and without a role. Only the IDs that its command carries say what it may use.</summary>
    private sealed record Automation : AutomationActor
    {
        public override bool Covers(ResourceCommandTarget target) => true;
    }

    private sealed class Interruption
    {
        public Func<object, Task>? AfterAuthorization { get; set; }

        public Func<int, Task>? AfterPlacementRead { get; set; }
    }

    private sealed class InterruptionBehavior<TRequest, TResponse>(
        Interruption interruption
    ) : IPipelineBehavior<TRequest, TResponse>
        where TRequest : IMediatorRequest<TResponse>
        where TResponse : notnull
    {
        public async Task<MediatorResult<TResponse>> Handle(
            TRequest request,
            RequestHandlerDelegate<TResponse> next,
            CancellationToken cancellationToken)
        {
            if (interruption.AfterAuthorization is { } interrupt)
                await interrupt(request);
            return await next();
        }
    }
}
