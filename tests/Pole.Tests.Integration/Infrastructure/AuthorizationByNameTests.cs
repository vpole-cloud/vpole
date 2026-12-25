// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Pole.Actors;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Mediator;
using Pole.Multitenancy.Primitives;
using Xunit;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>
///     The pipeline's check for a command that names its resource, the group of a new one, or another resource it uses.
/// </summary>
public sealed class AuthorizationByNameTests
{
    private const string Tenant = "tenant-1";
    private const string GroupA = "group-a";
    private const string GroupB = "group-b";
    private const string Write = "test/things.write";

    private static readonly TenantPermissionCatalog Catalog = new(
    [
        new TenantPermissionSet(
            "test/things",
            [new TenantPermission(Write, TenantPermissionScope.ResourceGroup, TenantRole.Member)]),
        new TenantPermissionSet(
            "test/gadgets",
            [
                new TenantPermission(
                    TenantAuthorizationPipeline.GadgetLocator.Read,
                    TenantPermissionScope.ResourceGroup,
                    TenantRole.Viewer),
                new TenantPermission(
                    TenantAuthorizationPipeline.GadgetLocator.Write,
                    TenantPermissionScope.ResourceGroup,
                    TenantRole.Admin),
            ]),
    ]);

    private static readonly UserActor User = new("user", "user@example.test", IsPlatformAdministrator: false);

    private readonly AuthorizedNames authorized = new();

    [Theory]
    [InlineData(TenantRole.Viewer, false)]
    [InlineData(TenantRole.Member, true)]
    [InlineData(TenantRole.Admin, true)]
    [InlineData(TenantRole.Owner, true)]
    public async Task The_role_in_the_named_target_s_group_decides(TenantRole role, bool allowed)
    {
        var access = Roles((GroupA, role));
        foreach (var (command, id) in new (ITenantOperation, string)[]
                 {
                     (new ChangeThing(Tenant, "a"), "thing-a"),
                     (new CreateThing(Tenant, "a"), GroupA),
                 })
        {
            var rejection = await SendAsync(command, access);

            if (allowed)
                Assert.Null(rejection);
            else
                Assert.Equal(Write, Assert.IsType<TenantPermissionRequired>(rejection).Permission);
            if (allowed)
                Assert.Equal(id, authorized.IdOf(command, User));
            else
                AssertNotAuthorized(command);
        }
    }

    [Theory]
    [InlineData("b")]
    [InlineData("missing")]
    [InlineData("")]
    public async Task A_hidden_and_a_missing_name_get_the_same_not_found(string name)
    {
        var access = Roles((GroupA, TenantRole.Owner));

        var change = new ChangeThing(Tenant, name);
        var thing = Assert.IsType<TenantResourceNotFound>(await SendAsync(change, access));
        Assert.Equal(name, thing.ResourceId);
        Assert.Equal(
            TenantAuthorizationPipeline.ThingLocator.NotFound with { ResourceIdName = "resourceName" },
            thing.Problem);
        AssertNotAuthorized(change);

        var create = new CreateThing(Tenant, name);
        var group = Assert.IsType<TenantResourceNotFound>(await SendAsync(create, access));
        Assert.Equal(name, group.ResourceId);
        Assert.Equal(
            TenantAuthorizationPipeline.ThingGroupLocator.NotFound with { ResourceIdName = "resourceGroupName" },
            group.Problem);
        AssertNotAuthorized(create);
    }

    /// <summary>A second command with an equal name is authorized again and never reuses the first one's ID.</summary>
    [Fact]
    public async Task The_authorized_ID_belongs_to_one_command_instance()
    {
        var command = new ChangeThing(Tenant, "a");
        Assert.Null(await SendAsync(command, Roles((GroupA, TenantRole.Member))));

        Assert.Equal("thing-a", authorized.IdOf(command, User));
        AssertNotAuthorized(command with { });
    }

    /// <summary>A handler must not take a command that nobody authorized for one of an automation actor.</summary>
    private void AssertNotAuthorized(ITenantOperation command)
    {
        Assert.Throws<InvalidOperationException>(() => authorized.IdOf(command, User));
        Assert.Throws<InvalidOperationException>(() => authorized.IdOf(command, new AnonymousActor()));
    }

    [Fact]
    public async Task An_automation_actor_is_covered_by_name_and_gets_no_authorized_ID()
    {
        var command = new ChangeThing(Tenant, "b");
        var covered = new ThingAutomation(new ResourceCommandTarget(Tenant, "Thing", "b", ResourceCommandEffect.Apply));
        var other = new ThingAutomation(new ResourceCommandTarget(Tenant, "Thing", "a", ResourceCommandEffect.Apply));

        Assert.Null(await SendAsync(command, Roles(), covered));
        Assert.Null(authorized.IdOf(command, covered));
        Assert.IsType<AutomationCommandNotCovered>(await SendAsync(command, Roles(), other));
    }

    /// <summary>The caller may create in group A, but the named gadget is in group B: only the role there counts.</summary>
    [Theory]
    [InlineData(TenantRole.Viewer, false)]
    [InlineData(TenantRole.Member, false)]
    [InlineData(TenantRole.Admin, true)]
    [InlineData(TenantRole.Owner, true)]
    public async Task The_role_in_the_group_of_another_named_resource_decides(TenantRole role, bool allowed)
    {
        var command = new CreateWithGadget(Tenant, "a", "b");

        var rejection = await SendAsync(command, Roles((GroupA, TenantRole.Owner), (GroupB, role)));

        if (allowed)
        {
            Assert.Null(rejection);
            Assert.Equal(GroupA, authorized.IdOf(command, User));
            Assert.Equal("gadget-b", authorized.TargetIdOf(command, command.Target, User));
        }
        else
        {
            Assert.Equal(
                TenantAuthorizationPipeline.GadgetLocator.Write,
                Assert.IsType<TenantPermissionRequired>(rejection).Permission);
            AssertTargetNotAuthorized(command, command.Target);
        }
    }

    [Theory]
    [InlineData("b")]
    [InlineData("missing")]
    [InlineData("")]
    public async Task Another_resource_with_a_hidden_or_missing_name_gets_the_same_not_found(string name)
    {
        var command = new CreateWithGadget(Tenant, "a", name);

        var rejection = Assert.IsType<TenantResourceNotFound>(
            await SendAsync(command, Roles((GroupA, TenantRole.Owner))));

        Assert.Equal(name, rejection.ResourceId);
        Assert.Equal(
            TenantAuthorizationPipeline.GadgetLocator.NotFound with { ResourceIdName = "resourceName" },
            rejection.Problem);
        AssertTargetNotAuthorized(command, command.Target);
    }

    [Fact]
    public async Task The_authorized_ID_of_another_resource_belongs_to_one_command_name_and_access()
    {
        var command = new CreateWithGadget(Tenant, "a", "a");
        Assert.Null(await SendAsync(command, Roles((GroupA, TenantRole.Owner))));

        Assert.Equal("gadget-a", authorized.TargetIdOf(command, command.Target, User));
        AssertTargetNotAuthorized(command with { }, command.Target);
        AssertTargetNotAuthorized(command, GadgetNamed("b"));
        AssertTargetNotAuthorized(command, GadgetNamed("a", ResourceAccess.Read));
        Assert.Throws<ArgumentException>(() => authorized.TargetIdOf(
            command,
            ResourceTarget.KnownNamed(
                TenantAuthorizationPipeline.GadgetLocator.TypeName,
                "gadget-a",
                ResourceAccess.Write),
            User));
    }

    [Fact]
    public async Task An_automation_actor_gets_no_authorized_ID_of_another_resource()
    {
        var command = new CreateWithGadget(Tenant, "a", "b");
        var actor = new ThingAutomation(new ResourceCommandTarget(Tenant, "Thing", "a", ResourceCommandEffect.Apply));

        Assert.Null(await SendAsync(command, Roles(), actor));
        Assert.Null(authorized.TargetIdOf(command, command.Target, actor));
    }

    /// <summary>Startup cannot see the targets of a request, so a type that no locator finds by name fails the request.</summary>
    [Fact]
    public async Task Another_resource_of_a_type_without_a_locator_by_name_is_a_server_error()
    {
        var command = new CreateWithGadget(Tenant, "a", "b", UnnamedLocator.TypeName);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SendAsync(command, Roles((GroupA, TenantRole.Owner), (GroupB, TenantRole.Owner))));
        AssertTargetNotAuthorized(command, command.Target);
    }

    private void AssertTargetNotAuthorized(ITenantOperation command, ResourceTarget target)
    {
        Assert.Throws<InvalidOperationException>(() => authorized.TargetIdOf(command, target, User));
        Assert.Throws<InvalidOperationException>(() => authorized.TargetIdOf(command, target, new AnonymousActor()));
    }

    private static ResourceTarget GadgetNamed(string name, ResourceAccess access = ResourceAccess.Write) =>
        ResourceTarget.KnownByName(TenantAuthorizationPipeline.GadgetLocator.TypeName, name, access);

    [Fact]
    public void Startup_requires_a_locator_by_name()
    {
        var byId = new ResourceGroupLocators(
        [
            new ResourceGroupLocatorRegistration(
                typeof(TenantAuthorizationPipeline.Thing),
                TenantAuthorizationPipeline.ThingLocator.NotFound,
                (_, _, _, _) => Task.FromResult<string?>(null)),
        ]);

        Assert.Contains(
            "no registered locator by name",
            OperationAccess.Validate(typeof(ChangeThing), Catalog, byId));
        Assert.Contains(
            "no locator finds groups by name",
            OperationAccess.Validate(typeof(CreateThing), Catalog, byId));
        Assert.Contains(
            "several resource-group targets",
            OperationAccess.Validate(typeof(AmbiguousThing), Catalog, byId));
        Assert.NotNull(ProductionFeatures.Locators.ResourceGroup?.LocateByName);
    }

    [Theory]
    [InlineData(TenantRole.Viewer, TenantRole.Owner, Write)]
    [InlineData(TenantRole.Owner, TenantRole.Viewer, Write)]
    [InlineData(TenantRole.Member, TenantRole.Member, null)]
    public async Task Both_resources_given_by_kind_need_the_permission_in_their_own_groups(
        TenantRole sourceRole,
        TenantRole targetRole,
        string? missing)
    {
        var command = new ConnectGadgets(Tenant, Gadget("a"), Gadget("b"));

        var rejection = await SendAsync(command, Roles((GroupA, sourceRole), (GroupB, targetRole)));

        if (missing is null)
        {
            Assert.Null(rejection);
            Assert.Equal(AuthorizedGadget("gadget-a"), authorized.ResourceOf(command, User));
            Assert.Equal(AuthorizedGadget("gadget-b"), authorized.TargetOf(command, command.Target, User));
        }
        else
        {
            Assert.Equal(missing, Assert.IsType<TenantPermissionRequired>(rejection).Permission);
            AssertTargetNotAuthorized(command, command.Target);
        }
    }

    [Theory]
    [InlineData("b")]
    [InlineData("missing")]
    [InlineData("")]
    public async Task A_resource_given_by_kind_with_a_hidden_or_missing_name_gets_the_same_not_found(string name)
    {
        foreach (var command in new[]
                 {
                     new ConnectGadgets(Tenant, Gadget(name), Gadget("a")),
                     new ConnectGadgets(Tenant, Gadget("a"), Gadget(name)),
                 })
        {
            var rejection = Assert.IsType<TenantResourceNotFound>(
                await SendAsync(command, Roles((GroupA, TenantRole.Owner))));

            Assert.Equal(name, rejection.ResourceId);
            Assert.Equal(
                TenantAuthorizationPipeline.GadgetLocator.NotFound with { ResourceIdName = "resourceName" },
                rejection.Problem);
            AssertTargetNotAuthorized(command, command.Target);
        }
    }

    /// <summary>
    ///     A kind that no feature registers, one in another case, a type name and a kind whose resources are found by ID
    ///     only. The answer is the same whether the other resource exists, is hidden or is missing.
    /// </summary>
    [Theory]
    [InlineData("Unknown")]
    [InlineData("gadget")]
    [InlineData(TenantAuthorizationPipeline.GadgetLocator.TypeName)]
    [InlineData(UnnamedLocator.Kind)]
    [InlineData("")]
    public async Task An_unsupported_kind_is_invalid_input_whatever_exists(string kind)
    {
        var access = Roles((GroupA, TenantRole.Owner));
        var unsupported = new ResourceReference(kind, "a");
        foreach (var other in new[] { "a", "b", "missing" })
        {
            var source = await SendAsync(new ConnectGadgets(Tenant, unsupported, Gadget(other)), access);
            Assert.Equal("source.kind", Assert.Single(Assert.IsType<RequestValidationRejected>(source).Errors).Key);

            var target = await SendAsync(new ConnectGadgets(Tenant, Gadget(other), unsupported), access);
            var error = Assert.Single(Assert.IsType<RequestValidationRejected>(target).Errors);
            Assert.Equal("target.kind", error.Key);
            Assert.Contains($"'{kind}'", Assert.Single(error.Value));
        }

        var both = await SendAsync(new ConnectGadgets(Tenant, unsupported, unsupported), access);
        Assert.Equal(
            ["source.kind", "target.kind"],
            Assert.IsType<RequestValidationRejected>(both).Errors.Keys.Order(StringComparer.Ordinal));
    }

    /// <summary>A handler that asks for anything but the authorized target gets an error, never another resource.</summary>
    [Fact]
    public async Task The_authorized_resource_belongs_to_one_command_kind_name_and_access()
    {
        var command = new ConnectGadgets(Tenant, Gadget("a"), Gadget("a"));
        Assert.Null(await SendAsync(command, Roles((GroupA, TenantRole.Owner))));

        Assert.Equal(AuthorizedGadget("gadget-a"), authorized.TargetOf(command, command.Target, User));
        foreach (var other in new[]
                 {
                     ResourceTarget.ByKind(Gadget("b"), Write, "target.kind"),
                     ResourceTarget.ByKind(new ResourceReference("Thing", "a"), Write, "target.kind"),
                     ResourceTarget.ByKind(
                         Gadget("a"),
                         TenantAuthorizationPipeline.GadgetLocator.Write,
                         "target.kind"),
                     ResourceTarget.ByKind(Gadget("a"), ResourceAccess.Write, "target.kind"),
                     GadgetNamed("a"),
                 })
            AssertTargetNotAuthorized(command, other);

        var copy = command with { };
        AssertTargetNotAuthorized(copy, copy.Target);
        Assert.Throws<InvalidOperationException>(() => authorized.ResourceOf(copy, User));
        // The ID alone would leave the handler to guess the type.
        AssertNotAuthorized(command);
    }

    [Fact]
    public async Task A_target_given_by_kind_can_ask_for_the_permission_of_its_own_type()
    {
        var command = new UseGadget(Tenant, "a", Gadget("b"));

        var rejection = await SendAsync(command, Roles((GroupA, TenantRole.Owner), (GroupB, TenantRole.Member)));
        Assert.Equal(
            TenantAuthorizationPipeline.GadgetLocator.Write,
            Assert.IsType<TenantPermissionRequired>(rejection).Permission);

        Assert.Null(await SendAsync(command, Roles((GroupA, TenantRole.Owner), (GroupB, TenantRole.Admin))));
        Assert.Equal(AuthorizedGadget("gadget-b"), authorized.TargetOf(command, command.Target, User));
    }

    [Fact]
    public async Task An_automation_actor_gets_no_authorized_resource_given_by_kind()
    {
        var command = new ConnectGadgets(Tenant, Gadget("a"), Gadget("b"));
        var actor = new ThingAutomation(new ResourceCommandTarget(Tenant, "Thing", "a", ResourceCommandEffect.Apply));

        Assert.Null(await SendAsync(command, Roles(), actor));
        Assert.Null(authorized.ResourceOf(command, actor));
        Assert.Null(authorized.TargetOf(command, command.Target, actor));
    }

    [Theory]
    [InlineData(TenantRole.Member, TenantRole.Viewer, false)]
    [InlineData(TenantRole.Viewer, TenantRole.Member, false)]
    [InlineData(TenantRole.Member, TenantRole.Member, true)]
    public async Task A_named_resource_of_two_groups_needs_the_permission_in_both(
        TenantRole roleInA,
        TenantRole roleInB,
        bool allowed)
    {
        var command = new ChangeLink(Tenant, "a-b");

        var rejection = await SendAsync(command, Roles((GroupA, roleInA), (GroupB, roleInB)));

        if (allowed)
        {
            Assert.Null(rejection);
            Assert.Equal(LinkLocator.AToB, authorized.IdOf(command, User));
        }
        else
        {
            Assert.Equal(Write, Assert.IsType<TenantPermissionRequired>(rejection).Permission);
            AssertNotAuthorized(command);
        }
    }

    [Theory]
    [InlineData("a-b", GroupA)]
    [InlineData("a-b", GroupB)]
    [InlineData("missing", GroupA)]
    [InlineData("without-groups", GroupA)]
    public async Task A_named_resource_with_either_group_hidden_is_not_found_like_a_missing_one(
        string name,
        string visible)
    {
        var command = new ChangeLink(Tenant, name);

        var rejection = Assert.IsType<TenantResourceNotFound>(
            await SendAsync(command, Roles((visible, TenantRole.Owner))));

        Assert.Equal(name, rejection.ResourceId);
        Assert.Equal(LinkLocator.NotFound with { ResourceIdName = "resourceName" }, rejection.Problem);
        AssertNotAuthorized(command);
    }

    [Fact]
    public void A_primary_resource_given_by_kind_is_one_declaration()
    {
        Assert.Equal(
            new ResourceGroupDeclaration(ResourceGroupDeclarationKind.ResourceByKind),
            Assert.Single(ResourceGroupDeclarations.Of(typeof(ConnectGadgets))));
        Assert.Null(OperationAccess.Validate(typeof(ConnectGadgets), Catalog));
    }

    [Theory]
    [InlineData("Gadget", "Gadget")]
    [InlineData(" ", "Other")]
    public void A_kind_is_registered_for_one_resource_type(string first, string second)
    {
        static ResourceGroupLocatorRegistration Registration(Type type, string kind) => new(
            type,
            TenantAuthorizationPipeline.GadgetLocator.NotFound,
            (_, _, _, _) => Task.FromResult<string?>(null),
            new NamedResourceType("test/" + type.Name, Write, Write, kind));

        Assert.Throws<InvalidOperationException>(() => new ResourceGroupLocators(
        [
            Registration(typeof(TenantAuthorizationPipeline.Thing), first),
            Registration(typeof(TenantAuthorizationPipeline.Gadget), second),
        ]));
    }

    private static ResourceReference Gadget(string name) =>
        new(TenantAuthorizationPipeline.GadgetLocator.Kind, name);

    private static AuthorizedResource AuthorizedGadget(string id) =>
        new(TenantAuthorizationPipeline.GadgetLocator.TypeName, id);

    private static TestResourceGroupAccess Roles(params (string Group, TenantRole Role)[] roles)
    {
        var access = new TestResourceGroupAccess();
        access.Grant(Tenant, roles.ToDictionary(item => item.Group, item => item.Role));
        return access;
    }

    private async Task<IMediatorRejection?> SendAsync(
        ITenantOperation command,
        IResourceGroupAccessResolver access,
        Actor? actor = null) => command switch
    {
        ChangeThing change => await SendAsync(change, access, actor),
        CreateThing create => await SendAsync(create, access, actor),
        CreateWithGadget create => await SendAsync(create, access, actor),
        ConnectGadgets connect => await SendAsync(connect, access, actor),
        UseGadget use => await SendAsync(use, access, actor),
        ChangeLink change => await SendAsync(change, access, actor),
        _ => throw new ArgumentOutOfRangeException(nameof(command)),
    };

    private async Task<IMediatorRejection?> SendAsync<TRequest>(
        TRequest command,
        IResourceGroupAccessResolver access,
        Actor? actor)
        where TRequest : IMediatorRequest<string>
    {
        var behavior = TenantAuthorizationPipeline.Create<TRequest>(
            Catalog,
            new TenantContextAccessor
            {
                Current = new TenantContext(Tenant, "Tenant 1", null, ResourceGroupRoles.None),
            },
            new HttpContextAccessor
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([], "test")) },
            },
            access,
            new Dictionary<string, string>
            {
                ["thing-a"] = GroupA, ["thing-b"] = GroupB, ["gadget-a"] = GroupA, ["gadget-b"] = GroupB,
            },
            [
                services => services.AddResourceGroupLocator<Unnamed, UnnamedLocator>(
                    new ResourceNotFoundProblem("unnamed.not-found", "Not found", "unnamedId"),
                    new NamedResourceType(
                        UnnamedLocator.TypeName,
                        TenantAuthorizationPipeline.GadgetLocator.Read,
                        TenantAuthorizationPipeline.GadgetLocator.Write,
                        UnnamedLocator.Kind)),
            ],
            authorizedNames: authorized,
            actor: actor);
        var handled = false;
        var result = await behavior.Handle(
            command,
            () =>
            {
                handled = true;
                return Task.FromResult<MediatorResult<string>>("handled");
            },
            CancellationToken.None);
        IMediatorRejection? rejection = result switch
        {
            string => null,
            PipelineRejected rejected => rejected.Reason,
        };
        Assert.Equal(rejection is null, handled);
        return rejection;
    }

    [RequiresTenantPermission(Write)]
    private sealed record ChangeThing(
        string TenantId,
        string ResourceName
    ) : IMediatorRequest<string>, ITenantResourceCommand,
        ITenantResourceByNameOperation<TenantAuthorizationPipeline.Thing>
    {
        public string ResourceKind => "Thing";
        public ResourceCommandEffect Effect => ResourceCommandEffect.Apply;
    }

    [RequiresTenantPermission(Write)]
    private sealed record CreateThing(
        string TenantId,
        string ResourceGroupName
    ) : IMediatorRequest<string>, ITenantResourceGroupByNameTarget;

    [RequiresTenantPermission(Write)]
    private sealed record AmbiguousThing(
        string TenantId,
        string ResourceName,
        string ResourceGroupName
    ) : IMediatorRequest<string>, ITenantResourceByNameOperation<TenantAuthorizationPipeline.Thing>,
        ITenantResourceGroupByNameTarget;

    /// <summary>Creates a thing that uses a gadget, like an instance that claims a database on an existing cluster.</summary>
    [RequiresTenantPermission(Write)]
    private sealed record CreateWithGadget(
        string TenantId,
        string ResourceGroupName,
        string Gadget,
        string GadgetType = TenantAuthorizationPipeline.GadgetLocator.TypeName
    ) : IMediatorRequest<string>, ITenantResourceCommand, ITenantResourceGroupByNameTarget,
        ITenantMultiResourceOperation
    {
        public string ResourceKind => "Thing";
        public string ResourceName => "a";
        public ResourceCommandEffect Effect => ResourceCommandEffect.Apply;
        public ResourceTarget Target => ResourceTarget.KnownByName(GadgetType, Gadget, ResourceAccess.Write);
        IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets => [Target];
    }

    /// <summary>Both resources are given by kind and name, like the source and destination of a connection.</summary>
    [RequiresTenantPermission(Write)]
    private sealed record ConnectGadgets(
        string TenantId,
        ResourceReference Source,
        ResourceReference Destination
    ) : IMediatorRequest<string>, ITenantResourceCommand, ITenantResourceByKindOperation,
        ITenantMultiResourceOperation
    {
        public string ResourceKind => "Thing";
        public string ResourceName => "a";
        public ResourceCommandEffect Effect => ResourceCommandEffect.Apply;
        public ResourceTarget Target => ResourceTarget.ByKind(Destination, Write, "target.kind");
        ResourceReference ITenantResourceByKindOperation.PrimaryResource => Source;
        string ITenantResourceByKindOperation.PrimaryResourceKindField => "source.kind";
        IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets => [Target];
    }

    /// <summary>Changes a thing that uses a gadget, like a Secret that is bound to its consumer.</summary>
    [RequiresTenantPermission(Write)]
    private sealed record UseGadget(
        string TenantId,
        string ResourceName,
        ResourceReference Gadget
    ) : IMediatorRequest<string>, ITenantResourceByNameOperation<TenantAuthorizationPipeline.Thing>,
        ITenantMultiResourceOperation
    {
        public ResourceTarget Target => ResourceTarget.ByKind(Gadget, ResourceAccess.Write, "gadget.kind");
        IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets => [Target];
    }

    [RequiresTenantPermission(Write)]
    private sealed record ChangeLink(
        string TenantId,
        string ResourceName
    ) : IMediatorRequest<string>, ITenantResourceByNameOperation<Link>;

    /// <summary>A named type whose resources are found by ID only.</summary>
    private sealed record Unnamed(
        string Id,
        string TenantId,
        string ResourceGroupId
    ) : IResourceGroupOwned;

    private sealed class UnnamedLocator : IResourceGroupLocator<Unnamed>
    {
        public const string TypeName = "test/unnamed";
        public const string Kind = "Unnamed";

        public Task<string?> LocateAsync(
            TenantReadScope scope,
            string resourceId,
            CancellationToken cancellationToken) => Task.FromResult<string?>(GroupB);
    }

    private sealed record ThingAutomation(
        ResourceCommandTarget Target
    ) : AutomationActor
    {
        public override bool Covers(ResourceCommandTarget target) => target == Target;
    }
}
