// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Application.Lifecycle;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Features.ResourceConnections.Application.Commands;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Application.Jobs;
using Pole.Features.ResourceConnections.Application.Kubernetes;
using Pole.Features.ResourceConnections.Application.Reconciliation;
using Pole.Features.ResourceConnections.Application.Recovery;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.SeaweedFS.Application.Commands;
using Pole.Features.SeaweedFS.Application.Lifecycle;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.WebServices.Application.Commands;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Endpoints;
using Pole.Features.WebServices.Domain;
using Pole.Tests.Integration.Infrastructure;
using Pole.Tests.Integration.ResourceConnections;
using Pole.Workloads;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>
///     The connections of a resource that is deleted but can be restored. SeaweedFS is never a source, so
///     the cases about both ends suspend the connections of web services directly.
/// </summary>
[Collection(IntegrationTestCollection.Global4)]
public sealed class SuspendedConnectionTests(
    MongoReplicaSetFixture fixture
) : SeaweedFSCommandTestBase(fixture)
{
    private const string Name = "objects";

    [Fact]
    public async Task A_restore_opens_the_same_connection_and_the_other_end_can_be_changed_all_the_time()
    {
        var service = await ConnectedServiceAsync();
        var original = await ConnectionAsync();
        await ChangeAsync(service, "connected");

        await DeleteInstanceAsync();

        var suspended = await ConnectionAsync();
        var deadline = Assert.IsType<DeletingSeaweedFSLifecycle>((await InstanceAsync(Requested)).Lifecycle)
            .DeletionDeadlineUtc;
        var waiting = Assert.IsType<SuspendedResourceConnection>(suspended.Lifecycle);
        Assert.Equal((null, deadline), (waiting.SourceRestorableUntilUtc, waiting.DestinationRestorableUntilUtc));
        Assert.True(suspended.Generation > original.Generation);
        Assert.IsType<ConnectionNameAlreadyExists>(
            Assert.IsType<ResourceConnectionCommandError>(
                    (await Services.SendAsUserAsync(
                        Data,
                        new CreateResourceConnection(
                            Data.TenantId,
                            Name,
                            new ResourceReference("WebService", service.Name),
                            new ResourceReference("WebService", service.Name),
                            "http"))).Value)
                .Value);
        await ChangeAsync(service, "deleted");
        await CloseAsync(suspended);
        await ChangeAsync(service, "closed");
        var usage = await UsageAsync();
        Assert.NotEqual(0, usage["StorageGb"]);

        Assert.Equal((0, 0), Lost(await RestoreInstanceAsync()));

        var restored = await ConnectionAsync();
        Assert.Equal((original.Id, original.Name), (restored.Id, restored.Name));
        Assert.True(restored.Generation > suspended.Generation);
        var active = Assert.IsType<ActiveResourceConnection>(restored.Lifecycle);
        Assert.Equal(Address(original), Address(restored));
        Assert.IsType<PendingConnectionApply>(active.Target.Status);
        Assert.Empty(active.RetiringTargets);
        // The deletion released nothing, so the restore charges nothing.
        Assert.Equal(usage, await UsageAsync());
        Assert.Empty(await RecordsAsync(original.Id, "pole/resource-connection.deletion-requested"));
        await ChangeAsync(service, "restored");
    }

    /// <summary>A policy write that was on its way when the connection was suspended must not open it.</summary>
    [Fact]
    public async Task A_late_answer_about_an_opened_policy_does_not_open_a_suspended_connection()
    {
        await ConnectedServiceAsync();
        var original = await ConnectionAsync();
        await DeleteInstanceAsync();
        var suspended = await ConnectionAsync();

        foreach (var generation in new[] { original.Generation, suspended.Generation })
            await Services.GetRequiredService<RecordResourceConnectionApply>()(
                Data.TenantId,
                original.Id,
                generation,
                null);

        Assert.Equal(suspended.Revision, (await ConnectionAsync()).Revision);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_connection_waits_until_both_ends_are_restored(bool sourceFirst)
    {
        var (source, destination) = await ConnectedServicesAsync();
        await SuspendAsync(source);
        var once = await ConnectionAsync();
        await SuspendAsync(destination);
        var twice = await ConnectionAsync();
        Assert.Equal(once.Generation, twice.Generation);
        var (first, second) = sourceFirst ? (source, destination) : (destination, source);

        Assert.Equal((0, 0), Lost(await RestoreAsync(first)));

        var waiting = Assert.IsType<SuspendedResourceConnection>((await ConnectionAsync()).Lifecycle);
        Assert.Equal(!sourceFirst, waiting.SourceRestorableUntilUtc is not null);
        Assert.Equal(sourceFirst, waiting.DestinationRestorableUntilUtc is not null);

        Assert.Equal((0, 0), Lost(await RestoreAsync(second)));
        Assert.IsType<ActiveResourceConnection>((await ConnectionAsync()).Lifecycle);
    }

    [Fact]
    public async Task A_connection_opens_at_the_port_that_the_other_end_has_now()
    {
        var (source, destination) = await ConnectedServicesAsync();
        await SuspendAsync(source);
        await ChangeAsync(destination, spec => WithPort(spec, 81, "9090", "http"));

        Assert.Equal((0, 0), Lost(await RestoreAsync(source)));

        Assert.Equal((81, 9090), Ports(await ConnectionAsync()));
    }

    /// <summary>
    ///     The change of the port does not see a suspended connection. It has to wait for the restore, or the connection
    ///     would keep the port that the restore read.
    /// </summary>
    [Fact]
    public async Task A_change_of_the_port_during_a_restore_is_not_missed()
    {
        var (source, destination) = await ConnectedServicesAsync();
        await SuspendAsync(source);
        Task? change = null;

        await RestoreAsync(
            source,
            beforeCommit: async () =>
            {
                change ??= ChangeAsync(destination, spec => WithPort(spec, 81, "9090", "http"));
                await Task.WhenAny(change, Task.Delay(TimeSpan.FromSeconds(1)));
            });
        await change!;

        Assert.Equal((81, 9090), Ports(await ConnectionAsync()));
    }

    /// <summary>A port that only suspended connections use can be renamed, and the last one can be removed.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_connection_without_its_endpoint_is_lost_and_does_not_stop_the_restore(
        bool hidden,
        bool withoutPorts)
    {
        var (source, destination) = await ConnectedServicesAsync(hidden ? "hidden" : "objects");
        var connection = await ConnectionAsync();
        await SuspendAsync(source);
        await ChangeAsync(
            destination,
            spec => withoutPorts
                ? spec with { Config = spec.Config with { PortMappings = [] } }
                : WithPort(spec, 80, "8080", "renamed"));

        var lost = await RestoreAsync(
            source,
            new ResourceGroupRoles(new Dictionary<string, TenantRole> { [source.ResourceGroupId] = TenantRole.Admin }));

        Assert.IsType<DeletingResourceConnection>((await ConnectionAsync()).Lifecycle);
        Assert.Equal(hidden ? (0, 1) : (1, 0), Lost(lost));
        if (!hidden)
        {
            var visible = Assert.Single(lost.Visible);
            Assert.Equal(
                (Name, source.Name, destination.Name),
                (visible.Name, visible.Source.Name, visible.Destination.Name));
        }

        var record = Assert.Single(await RecordsAsync(connection.Id, "pole/resource-connection.deletion-requested"));
        Assert.Equal(
            Data.User.UserId,
            Assert.IsType<Pole.Features.Audit.Domain.UserAuditActorRecord>(record.Actor).UserId);
    }

    /// <summary>A resource that is not deleted always has a placement, so a missing one is not the end.</summary>
    [Fact]
    public async Task A_connection_without_a_placement_stays_suspended_until_the_recovery_job_opens_it()
    {
        var (source, destination) = await ConnectedServicesAsync();
        await SuspendAsync(source);
        var placement = await DbContext.ResourceDeployments
            .Find(item => item.ResourceId == destination.Id)
            .SingleAsync();
        await DbContext.ResourceDeployments.DeleteOneAsync(item => item.Id == placement.Id);

        Assert.Equal((0, 0), Lost(await RestoreAsync(source)));
        await RecoverAsync();
        var waiting = Assert.IsType<SuspendedResourceConnection>((await ConnectionAsync()).Lifecycle);
        Assert.False(waiting.WaitsForRestore);

        await DbContext.ResourceDeployments.InsertOneAsync(placement);
        await RecoverAsync();
        Assert.IsType<ActiveResourceConnection>((await ConnectionAsync()).Lifecycle);
    }

    [Fact]
    public async Task The_recovery_job_does_not_open_a_connection_to_a_deleted_resource()
    {
        await ConnectedServiceAsync();
        await DeleteInstanceAsync();

        await RecoverAsync();

        var suspended = Assert.IsType<SuspendedResourceConnection>((await ConnectionAsync()).Lifecycle);
        Assert.IsType<CompletedConnectionCleanup>(Assert.Single(suspended.Targets).Status);
    }

    [Fact]
    public async Task An_erasure_deletes_the_connection_and_frees_its_name()
    {
        var service = await ConnectedServiceAsync();
        await DeleteInstanceAsync();
        Saved(await SendAsync(new EraseSeaweedFS(Data.TenantId, Requested)));
        Assert.IsType<SuspendedResourceConnection>((await ConnectionAsync()).Lifecycle);

        PurgeSeaweedFSBucketData unexpected = (_, _) => throw new InvalidOperationException("There is no bucket.");
        await ActivatorUtilities.CreateInstance<SeaweedFSRetentionJob>(Services, unexpected).ProcessAsync(default);

        Assert.IsType<PurgingSeaweedFSLifecycle>((await InstanceAsync(Requested)).Lifecycle);
        await CleanUpConnectionsAsync(Requested);
        Assert.Empty(await ConnectionsAsync());
        await Services.ConnectAsync(
            Data,
            Name,
            new ResourceReference("WebService", service.Name),
            new ResourceReference("WebService", service.Name),
            "http");
    }

    /// <summary>Its deletion is final, so the dialog lists the suspended connection too, and a restore finds nothing.</summary>
    [Fact]
    public async Task Deleting_the_other_end_for_good_deletes_the_connection()
    {
        var service = await ConnectedServiceAsync();
        await DeleteInstanceAsync();
        var deletion = Assert.IsType<ResourceDeletionConnections>(
            Assert.IsType<GetWebServiceDeletionOutcome>(
                    (await SendAsync(new GetWebServiceDeletionRequest(service.Name, Data.TenantId))).Value)
                .Value);
        Assert.Equal(Name, Assert.Single(deletion.Visible).Name);

        (await SendAsync(
                new DeleteWebService(Data.TenantId, service.Name, ConfirmedConnections: deletion.Confirmation)))
            .AssertSuccess();

        Assert.IsType<DeletingResourceConnection>((await ConnectionAsync()).Lifecycle);
        Assert.Equal((0, 0), Lost(await RestoreInstanceAsync()));
        Assert.IsType<DeletingResourceConnection>((await ConnectionAsync()).Lifecycle);
    }

    /// <summary>One of the two is first. Either way nothing leads to the deleted service.</summary>
    [Fact]
    public async Task A_restore_and_the_deletion_of_the_other_end_at_the_same_moment_leave_no_open_connection()
    {
        var service = await ConnectedServiceAsync();
        await DeleteInstanceAsync();
        var confirmation = (await DeletionOfAsync(service)).Confirmation;

        var restore = SendAsync(new RestoreSeaweedFS(Data.TenantId, Requested));
        var delete = SendAsync(new DeleteWebService(Data.TenantId, service.Name, ConfirmedConnections: confirmation));
        await Task.WhenAll(restore, delete);
        if ((await InstanceAsync(Requested)).Lifecycle is DeletingSeaweedFSLifecycle)
            await RestoreInstanceAsync();
        if ((await WebServices.Find(item => item.Id == service.Id).SingleAsync()).Lifecycle is not
            DeletingWebServiceLifecycle)
            (await SendAsync(new DeleteWebService(Data.TenantId, service.Name, ConfirmedConnections: confirmation)))
                .AssertSuccess();

        Assert.IsType<DeletingResourceConnection>((await ConnectionAsync()).Lifecycle);
    }

    /// <summary>The restore brings back access that was allowed before, so it needs no right in the other group.</summary>
    [Fact]
    public async Task A_restore_opens_a_connection_of_a_hidden_group_and_does_not_mention_it()
    {
        await ApplyGroupsAsync();
        await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup("hidden"));
        Saved(await SendAsync(Creation()));
        var service = await CreateWebServiceAsync(groupName: "hidden");
        await ConnectAsync(Name, new ResourceReference("WebService", service.Name));
        await DeleteInstanceAsync();
        var groups = new ResourceGroupRoles(
            new Dictionary<string, TenantRole>
            {
                [(await InstanceAsync(Requested)).ResourceGroupId] = TenantRole.Admin,
            });

        Assert.Equal((0, 0), Lost(await RestoreInstanceAsync(groups)));

        Assert.IsType<ActiveResourceConnection>((await ConnectionAsync()).Lifecycle);
    }

    [Fact]
    public async Task A_suspended_connection_made_by_hand_blocks_a_removal_by_Git_until_a_user_deletes_it()
    {
        ManifestFile[] files = [.. Declaration(), DeclaredCache()];
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        Saved(await SendAsync(Creation()));
        await ConnectAsync(Name, new ResourceReference("RedisService", "cache"));
        await DeleteInstanceAsync();
        ManifestFile[] kept =
        [
            AdoptionManifest("ResourceGroup", files) with { Path = "group.yaml" },
            AdoptionManifest("SeaweedFSService", files) with { Path = "store.yaml" },
        ];

        var blocker = Assert.Single(await BlockersAsync(kept));

        Assert.Equal(
            (Name, GitLifecycleBlockerManager.Manual, GitLifecyclePresence.Suspended),
            (blocker.Dependent.Address.Name, blocker.ManagedBy, blocker.Presence));
        Assert.IsType<ResourceConnectionSaved>(
            (await Services.SendAsUserAsync(Data, new DeleteResourceConnection(Data.TenantId, Name))).Value);
        await CleanUpConnectionsAsync(Requested);
        await RemoveFromRepositoryAsync(kept);
    }

    /// <summary>
    ///     The plan replaces the Redis that moves to another group and leaves the connection as it is, so it can never remove
    ///     the Redis. The refusal names the connection, whatever the plan does with it.
    /// </summary>
    [Theory]
    [InlineData("kept", GitLifecycleBlockerManager.ThisSourceKept, GitLifecyclePresence.Active)]
    [InlineData("suspended", GitLifecycleBlockerManager.ThisSourceKept, GitLifecyclePresence.Suspended)]
    [InlineData("adopted", GitLifecycleBlockerManager.Manual, GitLifecyclePresence.Active)]
    public async Task A_connection_that_stays_blocks_the_replacement_of_its_source(
        string connection,
        GitLifecycleBlockerManager managedBy,
        GitLifecyclePresence presence)
    {
        ManifestFile[] files = [.. Declaration(), DeclaredCache(), OtherGroup];
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        var destination = connection == "suspended" ? Requested : Declared;
        if (connection == "suspended")
            Saved(await SendAsync(Creation()));
        if (connection == "adopted")
            await ConnectAsync("declared", new ResourceReference("RedisService", "cache"), Declared);
        else
            Assert.Equal(
                RepositoryPipelineStatus.ConfigurationApplied,
                (await Apply([.. files, DeclaredConnection(destination)])).Status);
        if (connection == "suspended")
            await DeleteInstanceAsync();
        ManifestFile[] moved = [.. Declaration(), DeclaredCache("other-group"), OtherGroup];

        var blocker = Assert.Single(
            await BlockersAsync(
                connection == "adopted" ? [.. moved, DeclaredConnection(destination)] : moved,
                GitPreviewRemovalDisposition.Retain));

        Assert.Equal(
            ("declared", "cache", managedBy, presence),
            (blocker.Dependent.Address.Name, blocker.Required.Address.Name, blocker.ManagedBy, blocker.Presence));
    }

    /// <summary>The same commit removed the connection, so the restore neither opens nor misses it.</summary>
    [Fact]
    public async Task A_connection_that_Git_removed_does_not_come_back_with_the_instance()
    {
        ManifestFile[] files = [.. Declaration(), DeclaredCache(), DeclaredConnection()];
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        await RemoveFromRepositoryAsync(files, ["ResourceGroup", "RedisService"]);
        Assert.IsType<DeletingResourceConnection>((await ConnectionAsync()).Lifecycle);
        await CleanUpConnectionsAsync(Declared);
        await PauseSourceAsync();
        await RetainAsManualAsync();

        Assert.Equal((0, 0), Lost(await RestoreInstanceAsync(name: Declared)));

        Assert.IsType<ActiveSeaweedFSLifecycle>((await InstanceAsync(Declared)).Lifecycle);
        Assert.Empty(await ConnectionsAsync());
    }

    /// <summary>The removal waits for the end of the retention, and a source with such a run cannot be detached.</summary>
    private async Task PauseSourceAsync()
    {
        var owner = (await Services.GetRequiredService<GitRepositorySources>()
            .LoadAsync(Data.TenantId, source, default))!;
        var paused = await Services.GetRequiredService<GitSourceLifecycleStore>()
            .PauseAsync(
                new ChangeGitSourceActivity(owner.TenantId, owner.Id, owner.Revision, Data.UserId),
                TestAuditActors.User,
                default);
        Assert.Equal(GitSourceActivity.Paused, Assert.IsType<RepositorySource>(paused.Value).Activity);
    }

    private async Task<IReadOnlyList<GitLifecycleBlocker>> BlockersAsync(
        ManifestFile[] kept,
        GitPreviewRemovalDisposition removal = GitPreviewRemovalDisposition.Remove)
    {
        var owner = (await Services.GetRequiredService<GitRepositorySources>()
            .LoadAsync(Data.TenantId, source, default))!;
        repository.Publish(owner.Repository.ExternalRepositoryId, kept, "removed");
        var result = await Services.GetRequiredService<GitLifecyclePreviews>()
            .CreateAsync(
                new CreateLifecyclePreview(
                    new GitSourceIdentity(owner.TenantId, owner.Id),
                    owner.Revision,
                    new GitPreviewResourceChanges(removal)),
                default);
        return Assert.IsType<GitLifecycleDependencyRetained>(Assert.IsType<GitPreviewRejected>(result.Value).Failure)
            .Blockers!.Items;
    }

    private static readonly ManifestFile OtherGroup = new(
        "other-group.yaml",
        """
        apiVersion: gitops.vpole.cloud/v1alpha1
        kind: ResourceGroup
        metadata: { name: other-group }
        spec: {}
        """);

    private static ManifestFile DeclaredCache(string group = "objects") => new(
        "cache.yaml",
        $$"""
          apiVersion: gitops.vpole.cloud/v1alpha1
          kind: RedisService
          metadata:
            name: cache
          spec:
            resourceGroup: {{group}}
            placement:
              computeProfile: small
            storage:
              sizeGb: 4
              profile: redis-storage
            tags: []
          """);

    private static ManifestFile DeclaredConnection(string destination = Declared) => new(
        "connection.yaml",
        $$"""
          apiVersion: gitops.vpole.cloud/v1alpha1
          kind: ResourceConnection
          metadata:
            name: declared
          spec:
            source: { kind: RedisService, name: cache }
            destination: { kind: SeaweedFSService, name: {{destination}} }
            endpoint: s3
          """);

    private async Task<(WebService Source, WebService Destination)> ConnectedServicesAsync(
        string destinationGroup = "objects")
    {
        await ApplyGroupsAsync();
        if (destinationGroup != "objects")
            await DbContext.InsertResourceGroupAsync(Data.SeedResourceGroup(destinationGroup));
        var source = await CreateWebServiceAsync("front");
        var destination = await CreateWebServiceAsync("back", destinationGroup);
        await Services.ConnectAsync(
            Data,
            Name,
            new ResourceReference("WebService", source.Name),
            new ResourceReference("WebService", destination.Name),
            "http");
        return (source, destination);
    }

    private async Task<ResourceDeletionConnections> DeletionOfAsync(WebService service) =>
        Assert.IsType<ResourceDeletionConnections>(
            Assert.IsType<GetWebServiceDeletionOutcome>(
                    (await SendAsync(new GetWebServiceDeletionRequest(service.Name, Data.TenantId))).Value)
                .Value);

    private Task SuspendAsync(WebService service) => InRequestAsync(async (services, session) =>
    {
        Assert.IsType<ResourceConnectionsCascaded>(
            (await services.GetRequiredService<CascadeConnectionsForResourceDeletion>()(
                new CascadeConnectionsForResourceDeletionRequest(
                    Data.TenantId,
                    WebServiceResourceDeployment.ResourceType,
                    service.Id,
                    RestorableUntilUtc: DateTime.UtcNow.AddDays(7)),
                session)).Value);
        return true;
    });

    private Task<LostResourceConnections> RestoreAsync(
        WebService service,
        ResourceGroupRoles? groups = null,
        Func<Task>? beforeCommit = null) => InRequestAsync(
        async (services, session) =>
        {
            var restored = Assert.IsType<LostResourceConnections>(
                (await services.GetRequiredService<RestoreConnectionsForResource>()(
                    new RestoreConnectionsForResourceRequest(
                        Data.TenantId,
                        WebServiceResourceDeployment.ResourceType,
                        service.Id),
                    session,
                    default)).Value);
            if (beforeCommit is not null)
                await beforeCommit();
            return restored;
        },
        groups);

    /// <summary>One transaction in the scope of a request of the signed-in user.</summary>
    private async Task<T> InRequestAsync<T>(
        Func<IServiceProvider, IClientSessionHandle, Task<T>> work,
        ResourceGroupRoles? groups = null)
        where T : notnull
    {
        await using var request = Services.CreateAsyncScope();
        request.ServiceProvider
            .GetRequiredService<ActorContext>()
            .Establish(new UserActor(Data.User.UserId, Data.User.Email, IsPlatformAdministrator: false));
        request.ServiceProvider.GetRequiredService<ITenantContextAccessor>().Current = new TenantContext(
            Data.TenantId,
            "Test tenant",
            groups is null ? TenantRole.Member : null,
            groups ?? ResourceGroupRoles.None);
        return await request.ServiceProvider
            .GetRequiredService<MongoRunTransaction>()
            .InvokeOutcomeAsync<T>(async (transaction, _) =>
                transaction.Commit(await work(request.ServiceProvider, transaction.Session)));
    }

    /// <summary>What the reconciler records when the policies of a connection are gone.</summary>
    private async Task CloseAsync(ResourceConnection connection)
    {
        foreach (var target in Assert.IsType<SuspendedResourceConnection>(connection.Lifecycle).Targets)
            await Services.GetRequiredService<RecordResourceConnectionCleanup>()(
                connection.TenantId,
                connection.Id,
                target.Snapshot.PolicyLocation,
                connection.Generation,
                null);
        Assert.All(
            Assert.IsType<SuspendedResourceConnection>((await ConnectionAsync()).Lifecycle).Targets,
            target => Assert.IsType<CompletedConnectionCleanup>(target.Status));
    }

    [Fact]
    public async Task A_connection_that_fails_does_not_stop_the_recovery_of_the_others()
    {
        var (source, destination) = await ConnectedServicesAsync();
        await SuspendAsync(source);
        await DbContext.ResourceDeployments.DeleteManyAsync(item => item.ResourceId == destination.Id);
        await RestoreAsync(source);
        var waiting = await ConnectionAsync();
        var attempts = 0;
        LoadResourceConnectionRecoveryPage twice = (
            afterId, _,
            _) => Task.FromResult<IReadOnlyList<ResourceConnection>>(afterId is null ? [waiting, waiting] : []);
        ResumeResourceConnection resume = (_, _) => ++attempts == 1
            ? throw new InvalidOperationException("The first connection cannot be opened.")
            : Task.CompletedTask;
        IResourceConnectionPolicyTarget cluster = new FakePolicyTarget();

        await ActivatorUtilities.CreateInstance<ResourceConnectionRecoveryJob>(
                Services,
                twice,
                resume,
                ActivatorUtilities.CreateInstance<ResourceConnectionReconciler>(Services, cluster),
                cluster)
            .RecoverAsync();

        Assert.Equal(2, attempts);
    }

    private async Task RecoverAsync()
    {
        IResourceConnectionPolicyTarget cluster = new FakePolicyTarget();
        await ActivatorUtilities.CreateInstance<ResourceConnectionRecoveryJob>(
                Services,
                ActivatorUtilities.CreateInstance<ResourceConnectionReconciler>(Services, cluster),
                cluster)
            .RecoverAsync();
    }

    private async Task<ResourceConnection> ConnectionAsync() => Assert.Single(await ConnectionsAsync());

    private Task<List<Pole.Features.Audit.Domain.TenantAuditRecord>> RecordsAsync(string id, string action) => Fixture
        .Database
        .TenantAuditRecords()
        .Find(item => item.ActionId == action && item.Subjects.Any(subject => subject.Id == id))
        .ToListAsync();

    private static (int Visible, int Hidden) Lost(LostResourceConnections lost) =>
        (lost.Visible.Count, lost.HiddenCount);

    private static ConnectionTargetSnapshot Address(ResourceConnection connection) =>
        Assert.IsType<ActiveResourceConnection>(connection.Lifecycle).Target.Snapshot;

    private static (int Service, int Pod) Ports(ResourceConnection connection) => (
        Address(connection).DestinationServicePort, Address(connection).DestinationPort);

    private static WebServiceSpecDto WithPort(
        WebServiceSpecDto spec,
        int port,
        string target,
        string name) => spec with
    {
        Config = spec.Config with { PortMappings = [new PortMappingDto(port, target, "TCP", name)] },
    };
}
