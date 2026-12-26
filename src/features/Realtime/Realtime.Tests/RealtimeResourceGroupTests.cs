// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Realtime.Application;
using Pole.Features.Realtime.Contracts;
using Pole.Features.Tenants.Contracts;
using Xunit;

namespace Pole.Features.Realtime.Tests;

/// <summary>Resource-group topics: subscription, delivery and revocation against current group access.</summary>
public sealed class RealtimeResourceGroupTests
{
    private const string Tenant = "aaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Read = "test/fake.read";
    private const string AdminRead = "test/fake.admin-read";
    private const string GroupA = "group-a";
    private const string GroupB = "group-b";
    private const string Visible = "a00000000000000000000001";
    private const string Hidden = "b00000000000000000000002";
    private const string Missing = "c00000000000000000000003";

    [Fact]
    public async Task SubscriptionsAuthorizeTheLocatedGroupAndAcknowledgeHiddenAndMissingResourcesAlike()
    {
        var scenario = await Scenario.CreateAsync();
        scenario.Access.Limit(TenantRole.Viewer, GroupA);
        var viewer = scenario.Connect("viewer");

        var acknowledgements = await viewer.Hub.Subscribe(
        [
            Resource(Visible), Resource(Hidden), Resource(Missing), Resource("not-an-object-id"),
            new RealtimeSubscriptionRequest("listing", Tenant), new RealtimeSubscriptionRequest("tenant-wide", Tenant),
            new RealtimeSubscriptionRequest("admin", Tenant),
        ]);

        Assert.Equal([true, false, false, false, true, true, false], acknowledgements.Select(value => value.Covered));
        // The client cannot tell a hidden resource from a missing one: both are uncovered and hold no interest.
        Assert.Equal(
            acknowledgements[1] with { SubscriptionId = "", ResourceId = "" },
            acknowledgements[2] with { SubscriptionId = "", ResourceId = "" });
        Assert.Equal(
            [
                Resource(Visible), new RealtimeSubscriptionRequest("listing", Tenant),
                new RealtimeSubscriptionRequest("tenant-wide", Tenant)
            ],
            scenario.Subscriptions.Connections["viewer"].Select(value => value.Request));
        Assert.Empty(viewer.Client.AccessRevocations);
        Assert.Empty(viewer.Client.SubscriptionRevocations);
        Assert.Equal(3, (await viewer.Hub.Heartbeat()).Count);
    }

    [Fact]
    public async Task ClientCannotAssertAGroupForAResourceAndTenantMembershipStillGatesGroupTopics()
    {
        var scenario = await Scenario.CreateAsync();
        scenario.Access.Limit(TenantRole.Viewer, GroupA);
        var viewer = scenario.Connect("viewer");
        // The request has no group: a hidden resource stays hidden whatever the client knows about its group.
        Assert.False(Assert.Single(await viewer.Hub.Subscribe([Resource(Hidden)])).Covered);

        scenario.Members.Remove("viewer");
        await Assert.ThrowsAsync<HubException>(() => viewer.Hub.Subscribe([Resource(Visible)]));
        Assert.Equal([Tenant], viewer.Client.AccessRevocations);
        Assert.Empty(scenario.Subscriptions.Connections.GetValueOrDefault("viewer", []));
    }

    [Fact]
    public async Task RevokedGroupAccessEndsOnlyItsSubscriptionsWithoutReconnectingAndReconnectionStaysUncovered()
    {
        var scenario = await Scenario.CreateAsync();
        scenario.Access.Limit(TenantRole.Viewer, GroupA);
        var viewer = scenario.Connect("viewer");
        await viewer.Hub.Subscribe(
        [
            Resource(Visible), new RealtimeSubscriptionRequest("listing", Tenant),
            new RealtimeSubscriptionRequest("tenant-wide", Tenant),
        ]);

        scenario.Access.Limit(TenantRole.Viewer, GroupB);
        var retained = await viewer.Hub.Heartbeat();

        Assert.Equal(["listing", "tenant-wide"], retained.Select(value => value.Topic));
        Assert.Equal([Resource(Visible)], viewer.Client.SubscriptionRevocations);
        Assert.Empty(viewer.Client.AccessRevocations);
        Assert.Equal(2, scenario.Subscriptions.Connections["viewer"].Length);

        // Losing every group that grants the topic's permission ends the topic-wide subscription too.
        scenario.Access.Limit(TenantRole.Viewer);
        Assert.Equal(["tenant-wide"], (await viewer.Hub.Heartbeat()).Select(value => value.Topic));
        Assert.Empty(viewer.Client.AccessRevocations);

        var reconnected = scenario.Connect("viewer", "reconnected");
        scenario.Access.Limit(TenantRole.Viewer, GroupB);
        Assert.Equal(
            [false, true],
            (await reconnected.Hub.Subscribe([Resource(Visible), Resource(Hidden)])).Select(value => value.Covered));
        scenario.Access.Limit(TenantRole.Viewer, GroupA, GroupB);
        Assert.All(
            await reconnected.Hub.Subscribe([Resource(Visible), Resource(Hidden)]),
            value => Assert.True(value.Covered));
    }

    [Fact]
    public async Task DeliveryAuthorizesEachChangesGroupPerRecipientAndSendsChangesWithoutAGroupOnlyToAllGroupReaders()
    {
        var scenario = await Scenario.CreateAsync();
        scenario.Access.Limit(TenantRole.Viewer, GroupA);
        var viewer = scenario.Connect("viewer");
        var owner = scenario.Connect("owner");
        await viewer.Hub.Subscribe([new RealtimeSubscriptionRequest("listing", Tenant)]);
        await owner.Hub.Subscribe([new RealtimeSubscriptionRequest("listing", Tenant)]);
        var publisher = scenario.Publisher();

        await publisher.PublishAsync(new RealtimeChange("listing", Tenant, Visible, GroupA, 1));
        await publisher.PublishAsync(new RealtimeChange("listing", Tenant, Hidden, GroupB, 2));
        await publisher.PublishAsync(new RealtimeChange("listing", Tenant, Revision: 3));

        Assert.Equal([1L], scenario.Hub.Changes("viewer").Select(value => value.Revision!.Value));
        Assert.Equal([1L, 2L, 3L], scenario.Hub.Changes("owner").Select(value => value.Revision!.Value));
        Assert.DoesNotContain(scenario.Hub.Changes("viewer"), value => value.ResourceId == Hidden);
        Assert.Empty(scenario.Hub.AccessRevocations);
        Assert.Empty(scenario.Hub.SubscriptionRevocations);
        Assert.Single(scenario.Subscriptions.Connections["viewer"]);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            publisher.PublishAsync(new RealtimeChange("listing", ResourceGroupId: GroupA)));
    }

    [Fact]
    public async Task ResourceHiddenDuringAConnectionRevokesOnlyThatSubscriptionAtDelivery()
    {
        var scenario = await Scenario.CreateAsync();
        scenario.Access.Limit(TenantRole.Viewer, GroupA);
        var viewer = scenario.Connect("viewer");
        await viewer.Hub.Subscribe([Resource(Visible), new RealtimeSubscriptionRequest("tenant-wide", Tenant)]);
        var publisher = scenario.Publisher();

        // A change naming the visible resource with a group the recipient cannot read is not delivered.
        await publisher.PublishAsync(new RealtimeChange("resources", Tenant, Visible, GroupB, 1));
        Assert.Empty(scenario.Hub.Changes("viewer"));
        Assert.Empty(scenario.Hub.SubscriptionRevocations);
        await publisher.PublishAsync(new RealtimeChange("resources", Tenant, Visible, GroupA, 2));
        Assert.Equal([2L], scenario.Hub.Changes("viewer").Select(value => value.Revision!.Value));

        scenario.Access.Limit(TenantRole.Viewer, GroupB);
        await publisher.PublishAsync(new RealtimeChange("resources", Tenant, Visible, GroupA, 3));
        await publisher.PublishAsync(new RealtimeChange("tenant-wide", Tenant, Revision: 4));

        Assert.Equal([2L, 4L], scenario.Hub.Changes("viewer").Select(value => value.Revision!.Value));
        Assert.Equal([("viewer", Resource(Visible))], scenario.Hub.SubscriptionRevocations);
        Assert.Empty(scenario.Hub.AccessRevocations);
        Assert.Equal(
            ["tenant-wide"],
            scenario.Subscriptions.Connections["viewer"].Select(value => value.Request.Topic));
    }

    [Fact]
    public async Task MultiGroupChangeReachesOnlyRecipientsWhoReadEveryGroupItNames()
    {
        var scenario = await Scenario.CreateAsync();
        scenario.Access.Limit(TenantRole.Viewer, GroupA);
        scenario.Access.Limit(TenantRole.Member, GroupA, GroupB);
        scenario.Members["member"] = TenantMembershipRole.Member;
        var viewer = scenario.Connect("viewer");
        var member = scenario.Connect("member");
        var owner = scenario.Connect("owner");
        var connections = new RealtimeSubscriptionRequest("connections", Tenant);

        // Coverage follows the topic's permission in some group, as for any group topic: no all-groups exception.
        Assert.True(Assert.Single(await viewer.Hub.Subscribe([connections])).Covered);
        Assert.True(Assert.Single(await member.Hub.Subscribe([connections])).Covered);
        Assert.True(Assert.Single(await owner.Hub.Subscribe([connections])).Covered);
        var publisher = scenario.Publisher();

        await publisher.PublishAsync(new RealtimeChange("connections", Tenant, Visible, GroupA, 1));
        await publisher.PublishAsync(
            new RealtimeChange("connections", Tenant, Hidden, GroupA, 2, AdditionalResourceGroupIds: [GroupB]));
        await publisher.PublishAsync(
            new RealtimeChange("connections", Tenant, Hidden, GroupB, 3, AdditionalResourceGroupIds: [GroupA]));

        Assert.Equal([1L], scenario.Hub.Changes("viewer").Select(value => value.Revision!.Value));
        Assert.Equal([1L, 2L, 3L], scenario.Hub.Changes("member").Select(value => value.Revision!.Value));
        Assert.Equal([1L, 2L, 3L], scenario.Hub.Changes("owner").Select(value => value.Revision!.Value));
        // A hidden change never ends the subscription: the recipient still reads the topic in its own group.
        Assert.Empty(scenario.Hub.SubscriptionRevocations);
        Assert.Empty(scenario.Hub.AccessRevocations);

        // Additional groups only narrow a group change: never without its primary group or on another scope.
        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.PublishAsync(
            new RealtimeChange("connections", Tenant, Visible, AdditionalResourceGroupIds: [GroupA])));
        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.PublishAsync(
            new RealtimeChange("connections", Tenant, Visible, GroupA, AdditionalResourceGroupIds: [" "])));
        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.PublishAsync(
            new RealtimeChange("tenant-wide", Tenant, AdditionalResourceGroupIds: [GroupA])));
    }

    [Fact]
    public void ChangeWireShapeCarriesNoServerOnlyGroups()
    {
        var json = JsonSerializer.SerializeToElement(
            new RealtimeChange("connections", Tenant, Visible, GroupA, 1, AdditionalResourceGroupIds: [GroupB]),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Equal(
            [
                "generation", "observationVersion", "resourceGroupId", "resourceId", "revision", "tenantId", "topic",
                "version",
            ],
            json.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ResourceRemovedWhileDispatchingRevokesOnlyItsSubscriptionAndStillDeliversToGrantedSiblings()
    {
        var scenario = await Scenario.CreateAsync();
        scenario.Access.Limit(TenantRole.Viewer, GroupA);
        var viewer = scenario.Connect("viewer");
        var listing = new RealtimeSubscriptionRequest("resources", Tenant);
        await viewer.Hub.Subscribe([Resource(Visible), listing]);
        var publisher = scenario.Publisher();
        var loads = scenario.MemberLoads;
        // The first pass authorizes both subscriptions; the resource is deleted before the dispatch pass rechecks them.
        scenario.OnMemberLoad = count =>
        {
            if (count == loads + 3)
                scenario.Resources.Remove(Visible);
        };

        await publisher.PublishAsync(new RealtimeChange("resources", Tenant, Visible, GroupA, 1));

        Assert.Equal(loads + 4, scenario.MemberLoads);
        // The granted topic-wide sibling still receives the hint, once for the connection.
        Assert.Equal([1L], scenario.Hub.Changes("viewer").Select(value => value.Revision!.Value));
        Assert.Equal([("viewer", Resource(Visible))], scenario.Hub.SubscriptionRevocations);
        Assert.Empty(scenario.Hub.AccessRevocations);
        Assert.Equal([listing], scenario.Subscriptions.Connections["viewer"].Select(value => value.Request));

        // When the hidden subscription was the connection's only recipient, nothing is sent and nothing else ends.
        var alone = scenario.Connect("viewer", "alone");
        scenario.Resources[Visible] = GroupA;
        await alone.Hub.Subscribe([Resource(Visible)]);
        await viewer.Hub.Subscribe([new RealtimeSubscriptionRequest("tenant-wide", Tenant)]);
        loads = scenario.MemberLoads;
        scenario.OnMemberLoad = count =>
        {
            if (count == loads + 2)
                scenario.Resources.Remove(Visible);
        };
        await publisher.PublishAsync(new RealtimeChange("resources", Tenant, Visible, GroupA, 2));

        Assert.Empty(scenario.Hub.Changes("alone"));
        Assert.Equal(
            [("viewer", Resource(Visible)), ("alone", Resource(Visible))],
            scenario.Hub.SubscriptionRevocations);
        Assert.Empty(scenario.Subscriptions.Connections["alone"]);
        Assert.Empty(scenario.Hub.AccessRevocations);
    }

    [Fact]
    public async Task MembershipRemovalFencesGroupTopicsButOwnUserDiscoveryStillArrives()
    {
        var scenario = await Scenario.CreateAsync();
        var viewer = scenario.Connect("viewer");
        await viewer.Hub.Subscribe(
            [Resource(Visible), new RealtimeSubscriptionRequest("user-discovery", ResourceId: "viewer")]);
        var publisher = scenario.Publisher();

        scenario.Members.Remove("viewer");
        await publisher.PublishAsync(new RealtimeChange("resources", Tenant, Visible, GroupA, 1));
        await publisher.PublishAsync(new RealtimeChange("user-discovery", ResourceId: "viewer"));

        Assert.Equal(["user-discovery"], scenario.Hub.Changes("viewer").Select(value => value.Topic));
        Assert.Equal([("viewer", (string?)Tenant)], scenario.Hub.AccessRevocations);
        Assert.Empty(scenario.Hub.SubscriptionRevocations);
        Assert.Equal(
            ["user-discovery"],
            scenario.Subscriptions.Connections["viewer"].Select(value => value.Request.Topic));
    }

    /// <summary>The stored group roles through the production resolver, for a member without a tenant-wide role.</summary>
    [Fact]
    public async Task AGroupRoleCoversItsGroupAndNoTenantWideTopicUntilItEnds()
    {
        var roles = new Dictionary<string, TenantMembershipRole> { [GroupA] = TenantMembershipRole.Viewer };
        var catalog = Catalog();
        var locators = Locators(new Dictionary<string, string> { [Visible] = GroupA, [Hidden] = GroupB });
        var access = new RealtimeAccess(
            (
                    request, _,
                    _) =>
                Task.FromResult<LoadTenantMemberOutcome>(
                    new TenantMemberSnapshot(request.TenantId, request.UserId, null, roles)),
            Registry(
                RealtimeTopic.GroupScoped<FakeResource>("resources", Read),
                RealtimeTopic.TenantScoped("members", "test/fake.tenant"),
                new RealtimeTopic("any-member", RealtimeScope.Tenant)),
            new RealtimeResourceGroupAccess(
                new TenantPermissionEvaluatorFactory(catalog, new MembershipResourceGroupAccessResolver()),
                locators,
                new ServiceCollection().BuildServiceProvider()));
        var user = IdentityFixture.User();
        var all = new RealtimeSubscriptionRequest("resources", Tenant);

        Task<RealtimeAccessDecision> Subscribe(RealtimeSubscriptionRequest request) =>
            access.AuthorizeAsync(user, request, CancellationToken.None);

        Task<RealtimeAccessDecision> Deliver(string group) => access.AuthorizeDeliveryAsync(
            user,
            all,
            new RealtimeChange("resources", Tenant, ResourceGroupId: group),
            CancellationToken.None);

        Assert.Equal(RealtimeAccessDecision.Granted, await Subscribe(all));
        Assert.Equal(RealtimeAccessDecision.Granted, await Subscribe(Resource(Visible)));
        Assert.Equal(RealtimeAccessDecision.SubscriptionDenied, await Subscribe(Resource(Hidden)));
        Assert.Equal(RealtimeAccessDecision.Granted, await Deliver(GroupA));
        Assert.Equal(RealtimeAccessDecision.ChangeHidden, await Deliver(GroupB));
        Assert.Equal(
            RealtimeAccessDecision.SubscriptionDenied,
            await Subscribe(new RealtimeSubscriptionRequest("members", Tenant)));
        Assert.Equal(
            RealtimeAccessDecision.Granted,
            await Subscribe(new RealtimeSubscriptionRequest("any-member", Tenant)));

        roles.Remove(GroupA);

        Assert.Equal(RealtimeAccessDecision.SubscriptionDenied, await Deliver(GroupA));
    }

    [Fact]
    public void TopicsAreClassifiedAndGroupTopicsNameAResourceGroupPermissionAndALocatedType()
    {
        Assert.Throws<InvalidOperationException>(() => Registry(new RealtimeTopic("t", RealtimeScope.Platform, Read)));
        Assert.Throws<InvalidOperationException>(() => Registry(RealtimeTopic.TenantScoped("t", " ")));
        Assert.Throws<InvalidOperationException>(() =>
            Registry(new RealtimeTopic("t", RealtimeScope.Tenant, Read, typeof(FakeResource))));
        Assert.Throws<InvalidOperationException>(() =>
            Registry(new RealtimeTopic("t", RealtimeScope.Platform, ResourceType: typeof(FakeResource))));
        Assert.Throws<InvalidOperationException>(() => Registry(new RealtimeTopic("t", RealtimeScope.ResourceGroup)));
        Assert.Throws<InvalidOperationException>(() => Registry(new RealtimeTopic("t", (RealtimeScope)42)));
        Assert.Throws<InvalidOperationException>(() =>
            Registry(new RealtimeTopic("t", RealtimeScope.ResourceGroup, Read, typeof(FakeResource), "pole/fake")));

        var (catalog, locators) = (Catalog(), Locators(new Dictionary<string, string>()));
        Assert.Empty(Registry(RealtimeTopic.GroupScoped<FakeResource>("ok", Read)).Validate(catalog, locators));
        Assert.Empty(Registry(RealtimeTopic.GroupScoped("named", Read, "pole/fake")).Validate(catalog, locators));
        Assert.Empty(Registry(RealtimeTopic.TenantScoped("tenant", "test/fake.tenant")).Validate(catalog, locators));
        Assert.Single(Registry(RealtimeTopic.TenantScoped("group-scoped", Read)).Validate(catalog, locators));
        Assert.Single(
            Registry(RealtimeTopic.GroupScoped("undeclared", "test/fake.unknown")).Validate(catalog, locators));
        Assert.Single(
            Registry(RealtimeTopic.GroupScoped("tenant-scoped", "test/fake.tenant")).Validate(catalog, locators));
        Assert.Single(Registry(RealtimeTopic.GroupScoped<string>("unlocated", Read)).Validate(catalog, locators));
        Assert.Single(Registry(RealtimeTopic.GroupScoped("unnamed", Read, "pole/unknown")).Validate(catalog, locators));
    }

    [Fact]
    public async Task StartupRejectsAGroupTopicThatMultitenancyCannotAuthorize()
    {
        Task StartAsync(params RealtimeTopic[] topics) => new RealtimeTopicStartupValidation(
            new ServiceCollection().AddSingleton(Registry(topics))
                .AddSingleton(Catalog())
                .AddSingleton(Locators(new Dictionary<string, string>()))
                .BuildServiceProvider()).StartAsync(CancellationToken.None);

        await StartAsync(RealtimeTopic.GroupScoped<FakeResource>("resources", Read));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            StartAsync(RealtimeTopic.GroupScoped("tenant-scoped", "test/fake.tenant")));
        Assert.Contains("tenant-scoped", failure.Message, StringComparison.Ordinal);
        // Without a topic that names a permission, realtime starts without multitenancy services.
        await new RealtimeTopicStartupValidation(
            new ServiceCollection().AddSingleton(Registry(new RealtimeTopic("tenant-wide", RealtimeScope.Tenant)))
                .BuildServiceProvider()).StartAsync(CancellationToken.None);
    }

    private static RealtimeTopicRegistry Registry(params RealtimeTopic[] topics) => new(topics, new RealtimeOptions());

    private static RealtimeSubscriptionRequest Resource(string id) => new("resources", Tenant, id);

    private static TenantPermissionCatalog Catalog() => new(
    [
        new TenantPermissionSet(
            "test/fake",
            [
                new TenantPermission(Read, TenantPermissionScope.ResourceGroup, TenantRole.Viewer),
                new TenantPermission(AdminRead, TenantPermissionScope.ResourceGroup, TenantRole.Admin),
                new TenantPermission("test/fake.tenant", TenantPermissionScope.Tenant, TenantRole.Viewer),
            ]),
    ]);

    private static ResourceGroupLocators Locators(IReadOnlyDictionary<string, string> groups) => new(
    [
        new ResourceGroupLocatorRegistration(
            typeof(FakeResource),
            new ResourceNotFoundProblem("fake.not-found", "Not found", "fakeId"),
            (
                _, scope,
                id, _) => Task.FromResult(
                groups.TryGetValue(id, out var group) && scope.Includes(group) ? group : null),
            new NamedResourceType("pole/fake", Read, Read)),
    ]);

    private sealed record FakeResource;

    /// <summary>Limits a role to selected groups without storing group roles; other roles see every group.</summary>
    private sealed class GroupAccess : IResourceGroupAccessResolver
    {
        private readonly Dictionary<TenantRole, string[]> limits = [];

        public ResourceGroupSelection ReadableGroups(TenantContext context) => context.Role switch
        {
            null => SelectedResourceGroups.None,
            { } role when limits.TryGetValue(role, out var groups) => new SelectedResourceGroups(groups),
            _ => AllResourceGroups.Instance,
        };

        public TenantRole? RoleIn(TenantContext context, string resourceGroupId) => context.Role is { } role &&
            (!limits.TryGetValue(role, out var groups) || groups.Contains(resourceGroupId))
                ? role
                : null;

        public ResourceGroupSelection
            ReadableGroupsWhere(TenantContext context, Func<TenantRole, bool> roleQualifies) =>
            context.Role is { } role && roleQualifies(role) ? ReadableGroups(context) : SelectedResourceGroups.None;

        public void Limit(TenantRole role, params string[] groups) => limits[role] = groups;
    }

    private sealed class Scenario
    {
        public GroupAccess Access { get; } = new();

        public MemorySubscriptions Subscriptions { get; } = new();

        public MemoryTickets Tickets { get; } = new();

        public RecordingHub Hub { get; } = new();

        public Dictionary<string, TenantMembershipRole> Members { get; } = new()
        {
            ["viewer"] = TenantMembershipRole.Viewer,
            ["owner"] = TenantMembershipRole.Owner,
        };

        public RealtimeTopicRegistry Registry { get; private set; } = null!;

        public RealtimeAccess RealtimeAccess { get; private set; } = null!;

        /// <summary>The located resources and their groups; removing one deletes the resource.</summary>
        public Dictionary<string, string> Resources { get; } = new()
        {
            [Visible] = GroupA,
            [Hidden] = GroupB,
        };

        /// <summary>Runs before each membership load with its count, to change state while a caller awaits.</summary>
        public Action<int>? OnMemberLoad { get; set; }

        public int MemberLoads { get; private set; }

        public static async Task<Scenario> CreateAsync()
        {
            var scenario = new Scenario();
            foreach (var user in new[] { "viewer", "member", "owner" })
                await scenario.Tickets.StoreAsync(
                    new AuthenticationTicket(
                        IdentityFixture.User(user),
                        new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(1) },
                        RealtimeFeature.CookieScheme));
            scenario.Registry = new RealtimeTopicRegistry(
                [
                    RealtimeTopic.GroupScoped<FakeResource>("resources", Read),
                    RealtimeTopic.GroupScoped("listing", Read),
                    RealtimeTopic.GroupScoped("admin", AdminRead),
                    RealtimeTopic.GroupScoped("connections", Read),
                    new RealtimeTopic("tenant-wide", RealtimeScope.Tenant),
                    new RealtimeTopic("user-discovery", RealtimeScope.User),
                ],
                new RealtimeOptions());
            var catalog = Catalog();
            var locators = Locators(scenario.Resources);
            Assert.Empty(scenario.Registry.Validate(catalog, locators));
            scenario.RealtimeAccess = new RealtimeAccess(
                (
                    request, _,
                    _) =>
                {
                    scenario.OnMemberLoad?.Invoke(++scenario.MemberLoads);
                    return Task.FromResult<LoadTenantMemberOutcome>(
                        request.TenantId == Tenant && scenario.Members.TryGetValue(request.UserId, out var role)
                            ? new TenantMemberSnapshot(
                                request.TenantId,
                                request.UserId,
                                role,
                                TestMembership.NoGroupRoles)
                            : new TenantMemberMissing(request.TenantId, request.UserId));
                },
                scenario.Registry,
                new RealtimeResourceGroupAccess(
                    new TenantPermissionEvaluatorFactory(catalog, scenario.Access),
                    locators,
                    new ServiceCollection().BuildServiceProvider()));
            return scenario;
        }

        public Connection Connect(string user, string? connectionId = null)
        {
            var client = new RecordingClient(Hub, connectionId ?? user);
            var hub = new RealtimeHub(Subscriptions, Tickets, RealtimeAccess, [], TimeProvider.System)
            {
                Context = new CallerContext(connectionId ?? user, IdentityFixture.User(user)),
                Clients = new CallerClients(client),
            };
            return new Connection(hub, client);
        }

        public RealtimePublisher Publisher() => new(
            Subscriptions,
            Tickets,
            RealtimeAccess,
            Registry,
            Hub,
            TimeProvider.System);
    }

    private sealed record Connection(
        RealtimeHub Hub,
        RecordingClient Client
    );

    /// <summary>Records what each connection receives, from the hub caller or from the publisher.</summary>
    private sealed class RecordingHub : IHubContext<RealtimeHub, IRealtimeClient>, IHubClients<IRealtimeClient>
    {
        public List<(string Connection, RealtimeChange Change)> Delivered { get; } = [];

        public List<(string Connection, string? Tenant)> AccessRevocations { get; } = [];

        public List<(string Connection, RealtimeSubscriptionRequest Subscription)> SubscriptionRevocations { get; } =
            [];

        public IHubClients<IRealtimeClient> Clients => this;
        public IGroupManager Groups => throw new NotSupportedException();
        public IRealtimeClient All => throw new NotSupportedException();

        public IRealtimeClient Client(string connectionId) => new RecordingClient(this, connectionId);

        public IRealtimeClient AllExcept(IReadOnlyList<string> excludedConnectionIds) =>
            throw new NotSupportedException();

        IRealtimeClient IHubClients<IRealtimeClient>.Clients(IReadOnlyList<string> connectionIds) =>
            throw new NotSupportedException();

        public IRealtimeClient Group(string groupName) => throw new NotSupportedException();

        public IRealtimeClient GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) =>
            throw new NotSupportedException();

        IRealtimeClient IHubClients<IRealtimeClient>.Groups(IReadOnlyList<string> groupNames) =>
            throw new NotSupportedException();

        public IRealtimeClient User(string userId) => throw new NotSupportedException();
        public IRealtimeClient Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();

        public IReadOnlyList<RealtimeChange> Changes(string connection) => Delivered
            .Where(value => value.Connection == connection)
            .Select(value => value.Change)
            .ToArray();
    }

    private sealed class RecordingClient(
        RecordingHub hub,
        string connection
    ) : IRealtimeClient
    {
        public IReadOnlyList<string?> AccessRevocations =>
            hub.AccessRevocations
                .Where(value => value.Connection == connection)
                .Select(value => value.Tenant)
                .ToArray();

        public IReadOnlyList<RealtimeSubscriptionRequest> SubscriptionRevocations =>
            hub.SubscriptionRevocations
                .Where(value => value.Connection == connection)
                .Select(value => value.Subscription)
                .ToArray();

        public Task Changed(RealtimeChange change)
        {
            hub.Delivered.Add((connection, change));
            return Task.CompletedTask;
        }

        public Task SessionRevoked() => throw new InvalidOperationException("Group access never revokes the session.");

        public Task AccessRevoked(string? tenantId)
        {
            hub.AccessRevocations.Add((connection, tenantId));
            return Task.CompletedTask;
        }

        public Task SubscriptionRevoked(RealtimeSubscriptionRequest subscription)
        {
            hub.SubscriptionRevocations.Add((connection, subscription));
            return Task.CompletedTask;
        }
    }

    private sealed class CallerClients(
        RecordingClient client
    ) : IHubCallerClients<IRealtimeClient>
    {
        public IRealtimeClient Caller => client;
        public IRealtimeClient Others => throw new NotSupportedException();
        public IRealtimeClient All => throw new NotSupportedException();
        public IRealtimeClient OthersInGroup(string groupName) => throw new NotSupportedException();

        public IRealtimeClient AllExcept(IReadOnlyList<string> excludedConnectionIds) =>
            throw new NotSupportedException();

        public IRealtimeClient Client(string connectionId) => throw new NotSupportedException();
        public IRealtimeClient Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
        public IRealtimeClient Group(string groupName) => throw new NotSupportedException();

        public IRealtimeClient GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) =>
            throw new NotSupportedException();

        public IRealtimeClient Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
        public IRealtimeClient User(string userId) => throw new NotSupportedException();
        public IRealtimeClient Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();
    }

    private sealed class CallerContext(
        string connectionId,
        ClaimsPrincipal principal
    ) : HubCallerContext
    {
        public override string ConnectionId => connectionId;
        public override string UserIdentifier => principal.FindFirst("sub")!.Value;
        public override ClaimsPrincipal User => principal;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;

        public override void Abort()
        {
        }
    }
}
