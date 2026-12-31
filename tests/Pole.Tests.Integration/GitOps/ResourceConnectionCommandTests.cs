// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Audit.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.RedisServices.Contracts;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceConnections.Application;
using Pole.Features.ResourceConnections.Application.Commands;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Application.Declarations;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Domain;
using Pole.Mediator;
using Pole.Multitenancy.Primitives;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>
///     A connection from a service in one group to a service in another, made and deleted by a user and by a declaration.
///     Both entries end in the same state or are refused for the same reason.
/// </summary>
[Collection(IntegrationTestCollection.Global4)]
public sealed class ResourceConnectionCommandTests(
    MongoReplicaSetFixture fixture
) : ResourceCommandParityTestBase(fixture)
{
    private const string Source = "orders";
    private const string SourceGroup = "callers";
    private const string Destination = "cache";
    private const string DestinationGroup = "redis-group";

    private readonly CommandInterruption _interruption = new();

    private protected override ComparedResource Resource { get; } = new(
        "ResourceConnection",
        "ResourceConnections",
        "pole.resource-connections/",
        "pole/resource-connection.",
        IsWorkload: false);

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        services.AddSingleton(_interruption);
        services.AddScoped(typeof(IPipelineBehavior<,>), typeof(CommandInterruptionBehavior<,>));
    }

    [Fact]
    public async Task Creation_ends_in_the_same_state()
    {
        await ApplyServicesAsync();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(Declaration())).Status);
        Saved(await SendAsync(Creation()));

        await AssertSameStateAsync();
        await AssertSameSubjectsAsync("pole/resource-connection.created");
    }

    [Fact]
    public async Task Deletion_ends_in_the_same_state()
    {
        await Apply(Declaration());
        Saved(await SendAsync(Creation()));
        var generation = (await ConnectionAsync(Requested)).Generation;

        await RemoveFromRepositoryAsync(ServiceManifests());
        var saved = Saved(await SendAsync(new DeleteResourceConnection(Data.TenantId, Requested)));

        Assert.Equal(generation + 1, saved.Generation);
        await AssertSameStateAsync();
        await AssertSameSubjectsAsync("pole/resource-connection.deletion-requested");
        Assert.IsType<DeletingResourceConnection>((await ConnectionAsync(Declared)).Lifecycle);
    }

    [Fact]
    public async Task A_taken_name_is_refused()
    {
        await ApplyServicesAsync();
        Saved(await SendAsync(Creation(Declared)));
        var before = await CountsAsync();

        Assert.Equal(new ConnectionNameAlreadyExists(Declared), Refused(await SendAsync(Creation(Declared))));
        await AssertBlockedAsync(await Apply(Declaration()), nameof(DeclarationAdoptionRequired));

        Assert.Equal(before, await CountsAsync());
    }

    [Fact]
    public async Task An_endpoint_that_the_destination_does_not_publish_is_refused()
    {
        await ApplyServicesAsync();
        var before = await CountsAsync();

        Assert.IsType<ConnectionEndpointUnsupported>(
            Refused(await SendAsync(Creation() with { Endpoint = "missing" })));
        await AssertBlockedAsync(
            await Apply(Declaration(endpoint: "missing")),
            nameof(ConnectionDeclarationEndpointUnavailable));

        Assert.Equal(before, await CountsAsync());
    }

    [Fact]
    public async Task A_missing_resource_is_refused()
    {
        await ApplyServicesAsync();
        var before = await CountsAsync();

        foreach (var command in new[]
                 {
                     Creation() with { Source = new ResourceReference("RedisService", "missing") },
                     Creation() with { Destination = new ResourceReference("RedisService", "missing") },
                 })
            Assert.Equal(
                "missing",
                Assert.IsType<TenantResourceNotFound>(Rejection(await SendAsync(command))).ResourceId);
        Assert.NotEqual(
            RepositoryPipelineStatus.ConfigurationApplied,
            (await Apply(Declaration(destination: "missing"))).Status);

        Assert.Equal(before, await CountsAsync());
    }

    [Fact]
    public async Task A_destination_without_a_placement_is_refused()
    {
        await ApplyServicesAsync();
        var destination = await ServiceAsync(Destination);
        await DbContext.ResourceDeployments.DeleteOneAsync(item => item.ResourceId == destination.Id);
        var before = await CountsAsync();

        Assert.IsType<ConnectionDestinationHasNoPlacement>(Refused(await SendAsync(Creation())));
        // The missing placement can block the declared destination first, so the reason is not compared.
        Assert.NotEqual(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(Declaration())).Status);

        Assert.Equal(before, await CountsAsync());
    }

    /// <summary>Validation runs before authorization, which reads both references.</summary>
    [Fact]
    public async Task An_incomplete_request_is_refused_before_any_lookup()
    {
        var named = new ResourceReference("RedisService", "missing");
        foreach (var (command, field) in new[]
                 {
                     (Creation("Orders"), "Name"),
                     (Creation(new string('a', 31)), "Name"),
                     (Creation() with { Source = null! }, "Source"),
                     (Creation() with { Destination = null! }, "Destination"),
                     (Creation() with { Source = named with { Name = null! } }, "Source.Name"),
                     (Creation() with { Source = named with { Name = "or\0ders" } }, "Source.Name"),
                     (Creation() with { Destination = named with { Name = "ca\0che" } }, "Destination.Name"),
                     (Creation() with { Endpoint = "" }, "Endpoint"),
                 })
            Assert.Equal(
                field,
                Assert.Single(Assert.IsType<RequestValidationRejected>(Rejection(await SendAsync(command))).Errors)
                    .Key);
        Assert.Equal(
            "source.kind",
            Assert.Single(
                    Assert.IsType<RequestValidationRejected>(
                            Rejection(await SendAsync(Creation() with { Source = named with { Kind = null! } })))
                        .Errors)
                .Key);
        await AssertNothingCreatedAsync();
    }

    /// <summary>Both kinds can be named, but nothing connects from an object store or to a connection.</summary>
    [Fact]
    public async Task A_kind_that_cannot_be_the_source_or_the_destination_is_refused()
    {
        await ApplyServicesAsync();
        Saved(await SendAsync(Creation(Declared)));
        var group = await DbContext.ResourceGroups.Find(item => item.Name == SourceGroup).SingleAsync();
        await Fixture.Database.InsertSeaweedFSAsync(Data.TenantId, group.Id, "files");
        var before = await CountsAsync();

        Assert.IsType<ConnectionSourceUnsupported>(
            Refused(await SendAsync(Creation() with { Source = new ResourceReference("SeaweedFSService", "files") })));
        Assert.IsType<ConnectionEndpointUnsupported>(
            Refused(
                await SendAsync(
                    Creation() with { Destination = new ResourceReference("ResourceConnection", Declared) })));

        Assert.Equal(before, await CountsAsync());
    }

    [Theory]
    [InlineData(TenantRole.Viewer, TenantRole.Member, false)]
    [InlineData(TenantRole.Member, TenantRole.Viewer, false)]
    [InlineData(TenantRole.Member, TenantRole.Member, true)]
    public async Task A_user_needs_the_permission_in_both_groups(
        TenantRole sourceRole,
        TenantRole destinationRole,
        bool allowed)
    {
        await Apply(Declaration());
        var roles = await RolesAsync(sourceRole, destinationRole);

        var created = await SendAsync(Creation(), roles);
        if (allowed)
        {
            Saved(created);
            Saved(await SendAsync(new DeleteResourceConnection(Data.TenantId, Requested), roles));
            return;
        }

        Assert.Equal(
            ResourceConnectionsPermissions.Write,
            Assert.IsType<TenantPermissionRequired>(Rejection(created)).Permission);
        Saved(await SendAsync(Creation()));
        Assert.Equal(
            ResourceConnectionsPermissions.Delete,
            Assert.IsType<TenantPermissionRequired>(
                    Rejection(await SendAsync(new DeleteResourceConnection(Data.TenantId, Requested), roles)))
                .Permission);
        Assert.IsType<ActiveResourceConnection>((await ConnectionAsync(Requested)).Lifecycle);
    }

    /// <summary>Another service takes the name between the check of the role and the handler.</summary>
    [Theory]
    [InlineData(Source)]
    [InlineData(Destination)]
    public async Task A_user_connects_the_services_that_were_authorized_and_not_the_ones_with_their_names_now(
        string moved)
    {
        await ApplyServicesAsync();
        var (source, destination) = (await ServiceAsync(Source), await ServiceAsync(Destination));
        _interruption.AfterAuthorization = request =>
            request is CreateResourceConnection ? MoveNameAsync(moved) : Task.CompletedTask;

        Saved(await SendAsync(Creation()));

        await AssertConnectsAsync(Requested, source.Id, destination.Id);
    }

    [Theory]
    [InlineData(Source)]
    [InlineData(Destination)]
    public async Task Git_connects_the_services_of_its_accepted_plan_after_a_name_moved(string moved)
    {
        await ApplyServicesAsync();
        var (source, destination) = (await ServiceAsync(Source), await ServiceAsync(Destination));
        _interruption.AfterAuthorization = request =>
            request is CreateResourceConnection ? MoveNameAsync(moved) : Task.CompletedTask;

        // The run itself can end blocked: the renamed service is declared too.
        await Apply(Declaration());

        await AssertConnectsAsync(Declared, source.Id, destination.Id);
    }

    /// <summary>The service is deleted after Git accepted its plan. A deleted service keeps its placement.</summary>
    [Theory]
    [InlineData(Source)]
    [InlineData(Destination)]
    public async Task Git_connects_no_service_that_was_deleted_after_its_plan(string deleted)
    {
        await ApplyServicesAsync();
        _interruption.AfterAuthorization = async request =>
        {
            if (request is not CreateResourceConnection)
                return;
            var service = await ServiceAsync(deleted);
            await RedisResources.ReplaceOneAsync(
                item => item.Id == service.Id,
                service.BeginDeletion(DateTime.UtcNow, TimeSpan.FromDays(7)));
        };

        await AssertBlockedAsync(await Apply(Declaration()), nameof(ConnectionDeclarationUnavailable));

        Assert.Equal(0, await Connections.CountDocumentsAsync(FilterDefinition<ResourceConnection>.Empty));
    }

    [Fact]
    public async Task A_user_cannot_replace_the_authorized_IDs_with_accepted_ones()
    {
        await ApplyServicesAsync();
        var (source, destination) = (await ServiceAsync(Source), await ServiceAsync(Destination));
        var invented = Id();

        var saved = Saved(
            await SendAsync(
                Creation() with
                {
                    Accepted = new AcceptedResourceConnection(
                        invented,
                        new AuthorizedResource("pole/redis", destination.Id),
                        new AuthorizedResource("pole/redis", source.Id)),
                }));

        Assert.NotEqual(invented, saved.ConnectionId);
        await AssertConnectsAsync(Requested, source.Id, destination.Id);

        Saved(await SendAsync(Creation("other")));
        var other = await ConnectionAsync("other");
        Assert.IsType<ResourceConnectionDeletionConflict>(
            Refused(
                await SendAsync(
                    new DeleteResourceConnection(
                        Data.TenantId,
                        Requested,
                        Accepted: new ResourceConnectionPlanningVersion(
                            other.Id,
                            other.Revision,
                            other.ReferenceFence)))));
        Assert.All(
            await Connections.Find(FilterDefinition<ResourceConnection>.Empty).ToListAsync(),
            item => Assert.IsType<ActiveResourceConnection>(item.Lifecycle));
    }

    [Fact]
    public async Task A_deletion_refuses_an_accepted_version_that_is_outdated()
    {
        await ApplyServicesAsync();
        Saved(await SendAsync(Creation()));
        var current = await ConnectionAsync(Requested);
        var accepted = new ResourceConnectionPlanningVersion(current.Id, current.Revision, current.ReferenceFence);

        foreach (var outdated in new[]
                 {
                     accepted with { Revision = accepted.Revision + 1 },
                     accepted with { ReferenceFence = accepted.ReferenceFence + 1 },
                 })
            Assert.IsType<ResourceConnectionDeletionConflict>(
                Refused(await SendAsync(new DeleteResourceConnection(Data.TenantId, Requested, Accepted: outdated))));

        Assert.IsType<ActiveResourceConnection>((await ConnectionAsync(Requested)).Lifecycle);
        Saved(await SendAsync(new DeleteResourceConnection(Data.TenantId, Requested, Accepted: accepted)));
    }

    [Fact]
    public async Task An_automation_actor_without_accepted_IDs_changes_nothing()
    {
        await ApplyServicesAsync();
        Saved(await SendAsync(Creation(Declared)));
        var before = await CountsAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(Creation(), new Automation()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(
            new DeleteResourceConnection(Data.TenantId, Declared),
            new Automation()));

        Assert.Equal(before, await CountsAsync());
    }

    [Fact]
    public async Task A_deletion_does_not_reach_the_connection_that_took_the_name()
    {
        await ApplyServicesAsync();
        Saved(await SendAsync(Creation()));
        var authorized = await ConnectionAsync(Requested);
        var successor = authorized with { Id = Id() };
        _interruption.AfterAuthorization = async request =>
        {
            if (request is not DeleteResourceConnection)
                return;
            await Connections.DeleteOneAsync(item => item.Id == authorized.Id);
            await Connections.InsertOneAsync(successor);
        };

        Assert.Equal(
            new ResourceConnectionNameNotFound(Requested),
            Refused(await SendAsync(new DeleteResourceConnection(Data.TenantId, Requested))));

        Assert.IsType<ActiveResourceConnection>((await ConnectionAsync(Requested)).Lifecycle);
    }

    [Fact]
    public async Task A_deletion_with_another_version_is_refused()
    {
        await ApplyServicesAsync();
        Saved(await SendAsync(Creation()));
        var current = await ConnectionAsync(Requested);
        var before = await CountsAsync();

        foreach (var stale in new[]
                 {
                     new ResourceVersion(current.Id, current.Generation + 1),
                     new ResourceVersion(Id(), current.Generation),
                 })
            Assert.Equal(
                new ResourceConnectionVersionChanged(current.Id),
                Refused(await SendAsync(new DeleteResourceConnection(Data.TenantId, Requested, [stale]))));
        Assert.Equal(before, await CountsAsync());

        // An applied policy raises the revision, not the version that a user accepts.
        var applied = Assert.IsType<ConnectionApplyRecorded>(
                current.RecordApplied(current.Generation, DateTime.UtcNow).Value)
            .Connection;
        Assert.NotEqual(current.Revision, applied.Revision);
        await Connections.ReplaceOneAsync(item => item.Id == current.Id, applied);
        Saved(
            await SendAsync(
                new DeleteResourceConnection(
                    Data.TenantId,
                    Requested,
                    [new ResourceVersion(current.Id, current.Generation)])));
    }

    /// <summary>Git compares the version of its approved plan, also when only a planning fence moved.</summary>
    [Fact]
    public async Task A_removal_of_a_connection_that_changed_after_the_approval_is_refused()
    {
        await Apply(Declaration());
        var current = await ConnectionAsync(Declared);

        var run = await RunRemovalAsync(
            ServiceManifests(),
            () => Connections.UpdateOneAsync(
                item => item.Id == current.Id,
                Builders<ResourceConnection>.Update.Inc(item => item.ReferenceFence, 1)));

        Assert.IsNotType<GitRunWaitingCleanup>(run.State);
        Assert.IsType<ActiveResourceConnection>((await ConnectionAsync(Declared)).Lifecycle);
    }

    [Fact]
    public async Task A_repeated_deletion_changes_nothing()
    {
        await ApplyServicesAsync();
        Saved(await SendAsync(Creation()));
        var first = Saved(await SendAsync(new DeleteResourceConnection(Data.TenantId, Requested)));
        var before = await CountsAsync();
        var deleting = await ConnectionAsync(Requested);

        Assert.Equal(first, Saved(await SendAsync(new DeleteResourceConnection(Data.TenantId, Requested))));

        Assert.Equal(before, await CountsAsync());
        Assert.Equal(deleting.Revision, (await ConnectionAsync(Requested)).Revision);
    }

    [Fact]
    public async Task A_user_cannot_delete_a_connection_that_Git_owns()
    {
        await Apply(Declaration());
        var current = await ConnectionAsync(Declared);
        var before = await CountsAsync();

        foreach (var accepted in new[]
                 {
                     null,
                     new ResourceConnectionPlanningVersion(current.Id, current.Revision, current.ReferenceFence),
                 })
            Assert.IsType<ResourceConnectionGitOwned>(
                Refused(await SendAsync(new DeleteResourceConnection(Data.TenantId, Declared, Accepted: accepted))));

        Assert.Equal(before, await CountsAsync());
        Assert.IsType<ActiveResourceConnection>((await ConnectionAsync(Declared)).Lifecycle);
    }

    private CreateResourceConnection Creation(string name = Requested) => new(
        Data.TenantId,
        name,
        new ResourceReference("RedisService", Source),
        new ResourceReference("RedisService", Destination),
        RedisConnectionEndpoints.Redis.Id);

    /// <summary>The two services with their groups, without a connection.</summary>
    private static ManifestFile[] ServiceManifests() =>
    [
        .. RedisSnapshot(),
        .. RedisSnapshot()
            .Select(file => new ManifestFile(
                "source.yaml",
                file.Content
                    .Replace("name: cache\n", $"name: {Source}\n", StringComparison.Ordinal)
                    .Replace("private-cache", "private-orders", StringComparison.Ordinal)
                    .Replace(DestinationGroup, SourceGroup, StringComparison.Ordinal))),
    ];

    private static ManifestFile[] Declaration(string? endpoint = null, string destination = Destination) =>
    [
        .. ServiceManifests(),
        new ManifestFile(
            "connection.yaml",
            $$"""
              apiVersion: gitops.vpole.cloud/v1alpha1
              kind: ResourceConnection
              metadata:
                name: {{Declared}}
              spec:
                source: { kind: RedisService, name: {{Source}} }
                destination: { kind: RedisService, name: {{destination}} }
                endpoint: {{endpoint ?? RedisConnectionEndpoints.Redis.Id}}
              """),
    ];

    private async Task ApplyServicesAsync() => Assert.Equal(
        RepositoryPipelineStatus.ConfigurationApplied,
        (await Apply(ServiceManifests(), commit: "services")).Status);

    private Task<Redis> ServiceAsync(string name) => RedisResources.Find(item => item.Name == name).SingleAsync();

    private Task<ResourceConnection> ConnectionAsync(string name) =>
        Connections.Find(item => item.Name == name).SingleAsync();

    private async Task<ResourceGroupRoles> RolesAsync(TenantRole source, TenantRole destination)
    {
        var groups = await DbContext.ResourceGroups.Find(FilterDefinition<ResourceGroup>.Empty).ToListAsync();
        return new ResourceGroupRoles(
            groups.ToDictionary(group => group.Id, group => group.Name == SourceGroup ? source : destination));
    }

    /// <summary>The service keeps its ID under another name, and a new one gets its old name.</summary>
    private async Task MoveNameAsync(string name)
    {
        var service = await ServiceAsync(name);
        await RedisResources.ReplaceOneAsync(item => item.Id == service.Id, service with { Name = $"{name}-old" });
        await RedisResources.InsertOneAsync(service with { Id = Id() });
    }

    private async Task AssertConnectsAsync(
        string name,
        string sourceId,
        string destinationId)
    {
        var connection = await ConnectionAsync(name);
        Assert.Equal((sourceId, destinationId), (connection.SourceResourceId, connection.DestinationResourceId));
    }

    /// <summary>Each entry names both services in their own groups, and the connection in both.</summary>
    private async Task AssertSameSubjectsAsync(string action)
    {
        var (source, destination) = (await ServiceAsync(Source), await ServiceAsync(Destination));
        foreach (var name in new[] { Declared, Requested })
        {
            var connection = await ConnectionAsync(name);
            var record = Assert.Single(
                await Fixture.Database.AuditRecordsForAsync(Data.TenantId, connection.Id),
                item => item.ActionId == action);
            Assert.Equal(name == Requested, record.Actor is UserAuditActorRecord);
            Assert.Equal(
                [
                    ("pole/redis", source.Id, Source, source.ResourceGroupId),
                    ("pole/redis", destination.Id, Destination, destination.ResourceGroupId),
                    ("pole/resource-connection", connection.Id, name, source.ResourceGroupId),
                ],
                record.Subjects.Select(item => (item.Type, item.Id, item.Name, item.ResourceGroupId)));
            Assert.Equal([destination.ResourceGroupId], record.Subjects[^1].AdditionalResourceGroupIds);
        }
    }

    private static ResourceConnectionSaved Saved(MediatorResult<ResourceConnectionCommandOutcome> result)
    {
        var outcome = Assert.IsType<ResourceConnectionCommandOutcome>(result.Value);
        if (outcome.Value is ResourceConnectionCommandError error)
            Assert.Fail($"The command was refused: {error.Value}");
        return Assert.IsType<ResourceConnectionSaved>(outcome.Value);
    }

    private static object Refused(MediatorResult<ResourceConnectionCommandOutcome> result) => Assert
        .IsType<ResourceConnectionCommandError>(Assert.IsType<ResourceConnectionCommandOutcome>(result.Value).Value)
        .Value!;

    private static IMediatorRejection Rejection(MediatorResult<ResourceConnectionCommandOutcome> result) =>
        Assert.IsType<PipelineRejected>(result.Value).Reason;

    /// <summary>Work without a user and without a role. Only the IDs that its command carries say what it may use.</summary>
    private sealed record Automation : AutomationActor
    {
        public override bool Covers(ResourceCommandTarget target) => true;
    }
}
