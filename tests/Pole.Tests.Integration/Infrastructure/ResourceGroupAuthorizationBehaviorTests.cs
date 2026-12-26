// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Pole.Actors;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Mediator;
using Pole.Multitenancy.Primitives;
using Xunit;
using Xunit.Sdk;
using static Pole.Tests.Integration.Infrastructure.TenantAuthorizationPipeline;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>Builds the production tenant authorization behavior around a test resolver and locator.</summary>
internal static class TenantAuthorizationPipeline
{
    public static TenantAuthorizationBehavior<TRequest, string> Create<TRequest>(
        TenantPermissionCatalog catalog,
        ITenantContextAccessor tenantContextAccessor,
        IHttpContextAccessor httpContextAccessor,
        IResourceGroupAccessResolver? resolver = null,
        IReadOnlyDictionary<string, string>? thingGroups = null,
        IEnumerable<Action<IServiceCollection>>? registrations = null,
        AuthorizedNames? authorizedNames = null,
        Actor? actor = null)
        where TRequest : IMediatorRequest<string>
    {
        var services = new ServiceCollection();
        services.AddSingleton(tenantContextAccessor);
        services.AddSingleton(catalog);
        services.AddSingleton(authorizedNames ?? new AuthorizedNames());
        services.AddSingleton<IResourceGroupAccessResolver>(resolver ?? new MembershipResourceGroupAccessResolver());
        services.AddScoped<ITenantPermissionEvaluator, TenantPermissionEvaluator>();
        services.AddResourceGroupLocator<Thing, ThingLocator>(ThingLocator.NotFound);
        services.AddResourceGroupLocator<Gadget, GadgetLocator>(
            GadgetLocator.NotFound,
            new NamedResourceType(GadgetLocator.TypeName, GadgetLocator.Read, GadgetLocator.Write, GadgetLocator.Kind));
        services.AddMultiGroupResourceLocator<Link, LinkLocator>(LinkLocator.NotFound);
        services.AddResourceGroupLocator<ThingGroup, ThingGroupLocator>(
            ThingGroupLocator.NotFound,
            isResourceGroup: true);
        services.AddSingleton(new ThingGroups(thingGroups ?? new Dictionary<string, string>()));
        foreach (var register in registrations ?? [])
            register(services);
        var provider = services.BuildServiceProvider().CreateScope().ServiceProvider;
        return new TenantAuthorizationBehavior<TRequest, string>(
            tenantContextAccessor,
            provider.GetRequiredService<ITenantPermissionEvaluator>(),
            catalog,
            provider.GetRequiredService<ResourceGroupAuthorizer>(),
            actor is null ? ActorOf(httpContextAccessor.HttpContext?.User) : Established(actor));
    }

    private static ActorContext Established(Actor actor)
    {
        var actors = new ActorContext();
        actors.Establish(actor);
        return actors;
    }

    /// <summary>The actor the production middleware derives from the caller, who always has a user ID here.</summary>
    private static ActorContext ActorOf(ClaimsPrincipal? caller)
    {
        var actors = new ActorContext();
        if (caller?.Identity?.IsAuthenticated != true)
        {
            actors.Establish(new AnonymousActor());
            return actors;
        }

        var identified = new ClaimsPrincipal(
            new ClaimsIdentity([.. caller.Claims, new Claim(Claims.UserId, "test-user")], "test"));
        actors.Establish(identified.ToActor());
        return actors;
    }

    public sealed record Thing(
        string Id,
        string TenantId,
        string ResourceGroupId
    ) : IResourceGroupOwned;

    public sealed record ThingGroups(
        IReadOnlyDictionary<string, string> GroupById
    );

    /// <summary>A thing's name is its ID without the "thing-" prefix.</summary>
    public sealed class ThingLocator(
        ThingGroups things
    ) : IResourceNameLocator<Thing>
    {
        public static ResourceNotFoundProblem NotFound { get; } = new("things.not-found", "Thing not found", "thingId");

        public Task<string?> LocateAsync(
            TenantReadScope scope,
            string resourceId,
            CancellationToken cancellationToken) => Task.FromResult(
            things.GroupById.TryGetValue(resourceId, out var group) && scope.Includes(group) ? group : null);

        public async Task<LocatedResource?> LocateByNameAsync(
            TenantReadScope scope,
            string name,
            CancellationToken cancellationToken) =>
            await LocateAsync(scope, "thing-" + name, cancellationToken) is { } group
                ? new LocatedResource("thing-" + name, group)
                : null;
    }

    /// <summary>The resource group itself, as creations name it.</summary>
    public sealed record ThingGroup(
        string Id,
        string TenantId
    ) : ITenantOwned;

    /// <summary>A group's name is its ID without the "group-" prefix.</summary>
    public sealed class ThingGroupLocator(
        ThingGroups things
    ) : IResourceNameLocator<ThingGroup>
    {
        public static ResourceNotFoundProblem NotFound { get; } = new("groups.not-found", "Group not found", "groupId");

        public Task<string?> LocateAsync(
            TenantReadScope scope,
            string resourceId,
            CancellationToken cancellationToken) => Task.FromResult(
            things.GroupById.Values.Contains(resourceId) && scope.Includes(resourceId) ? resourceId : null);

        public async Task<LocatedResource?> LocateByNameAsync(
            TenantReadScope scope,
            string name,
            CancellationToken cancellationToken) => await LocateAsync(scope, "group-" + name, cancellationToken) is
            { } id
            ? new LocatedResource(id, id)
            : null;
    }

    /// <summary>A second resource type, also registered under a stable name like a secret consumer.</summary>
    public sealed record Gadget(
        string Id,
        string TenantId,
        string ResourceGroupId
    ) : IResourceGroupOwned;

    /// <summary>A gadget's name is its ID without the "gadget-" prefix.</summary>
    public sealed class GadgetLocator(
        ThingGroups things
    ) : IResourceNameLocator<Gadget>
    {
        public const string TypeName = "test/gadget";
        public const string Kind = "Gadget";
        public const string Read = "test/gadgets.read";
        public const string Write = "test/gadgets.write";

        public static ResourceNotFoundProblem NotFound { get; }
            = new("gadgets.not-found", "Gadget not found", "gadgetId");

        public Task<string?> LocateAsync(
            TenantReadScope scope,
            string resourceId,
            CancellationToken cancellationToken) => Task.FromResult(
            things.GroupById.TryGetValue(resourceId, out var group) && scope.Includes(group) ? group : null);

        public async Task<LocatedResource?> LocateByNameAsync(
            TenantReadScope scope,
            string name,
            CancellationToken cancellationToken) =>
            await LocateAsync(scope, "gadget-" + name, cancellationToken) is { } group
                ? new LocatedResource("gadget-" + name, group)
                : null;
    }
}

/// <summary>A resource of two groups, like a connection from a resource in one group to a resource in another.</summary>
internal sealed record Link(
    string Id,
    string TenantId
) : ITenantOwned;

/// <summary>
///     Returns the groups as stored, without removing a repeated group, so the authorizer must handle it. A link's name
///     is its ID without the "link-" prefix.
/// </summary>
internal sealed class LinkLocator : IMultiGroupResourceNameLocator<Link>
{
    public const string AToB = "link-a-b";
    public const string AToA = "link-a-a";
    public const string WithoutGroups = "link-without-groups";

    private static readonly IReadOnlyDictionary<string, string[]> GroupsById = new Dictionary<string, string[]>
    {
        [AToB] = ["group-a", "group-b"],
        [AToA] = ["group-a", "group-a"],
        [WithoutGroups] = [],
    };

    public static ResourceNotFoundProblem NotFound { get; } = new("links.not-found", "Link not found", "linkId");

    public Task<IReadOnlyList<string>?> LocateAsync(
        TenantReadScope scope,
        string resourceId,
        CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>?>(
        GroupsById.TryGetValue(resourceId, out var groups) && groups.All(scope.Includes) ? groups : null);

    public async Task<LocatedMultiGroupResource?> LocateByNameAsync(
        TenantReadScope scope,
        string name,
        CancellationToken cancellationToken) => await LocateAsync(scope, "link-" + name, cancellationToken) is
        { } groups
        ? new LocatedMultiGroupResource("link-" + name, groups)
        : null;
}

/// <summary>The pipeline's resource-group check for each declared target.</summary>
public sealed class ResourceGroupAuthorizationBehaviorTests
{
    private const string Tenant = "tenant-1";
    private const string Read = "test/things.read";
    private const string Write = "test/things.write";
    private const string Manage = "test/things.manage";
    private const string GroupA = "group-a";
    private const string GroupB = "group-b";
    private const string ThingInA = "thing-a";
    private const string ThingInB = "thing-b";
    private const string GadgetInA = "gadget-a";
    private const string GadgetInB = "gadget-b";

    private static readonly TenantPermissionCatalog Catalog = new(
    [
        new TenantPermissionSet(
            "test/things",
            [
                new TenantPermission(Read, TenantPermissionScope.ResourceGroup, TenantRole.Viewer),
                new TenantPermission(Write, TenantPermissionScope.ResourceGroup, TenantRole.Member),
                new TenantPermission(Manage, TenantPermissionScope.Tenant, TenantRole.Admin),
            ]),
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

    [Fact]
    public async Task A_located_resource_is_authorized_in_its_group()
    {
        var access = new TestResourceGroupAccess();
        access.Grant(Tenant, new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Member });

        Assert.Equal("handled", await AllowedAsync(new WriteThing(Tenant, ThingInA), TenantRole.Owner, access));
    }

    [Theory]
    [InlineData(ThingInB)]
    [InlineData("missing")]
    public async Task A_hidden_or_missing_resource_is_not_found(string thingId)
    {
        var access = new TestResourceGroupAccess();
        access.Select(Tenant, GroupA);

        var rejection = await RejectedAsync(new WriteThing(Tenant, thingId), TenantRole.Owner, access);

        var notFound = Assert.IsType<TenantResourceNotFound>(rejection);
        Assert.Equal(thingId, notFound.ResourceId);
        Assert.Equal(TenantAuthorizationPipeline.ThingLocator.NotFound, notFound.Problem);
    }

    [Fact]
    public async Task A_visible_resource_is_denied_when_its_group_role_lacks_the_permission()
    {
        var access = new TestResourceGroupAccess();
        access.Grant(Tenant, new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Viewer });

        Assert.Equal("handled", await AllowedAsync(new ReadThing(Tenant, ThingInA), TenantRole.Owner, access));
        var rejection = await RejectedAsync(new WriteThing(Tenant, ThingInA), TenantRole.Owner, access);
        Assert.Equal(Write, Assert.IsType<TenantPermissionRequired>(rejection).Permission);
    }

    /// <summary>A group-scoped operation has no tenant-level check, so a group role alone suffices.</summary>
    [Fact]
    public async Task The_group_role_decides_without_a_tenant_level_check()
    {
        var access = new TestResourceGroupAccess();
        access.Grant(Tenant, new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Member });

        Assert.Equal("handled", await AllowedAsync(new WriteThing(Tenant, ThingInA), TenantRole.Viewer, access));
        Assert.Equal("handled", await AllowedAsync(new CreateThing(Tenant, GroupA), TenantRole.Viewer, access));
    }

    [Fact]
    public async Task A_creation_is_denied_in_a_group_without_the_permission()
    {
        var access = new TestResourceGroupAccess();
        access.Grant(Tenant, new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Viewer });

        foreach (var group in new[] { GroupA, GroupB })
        {
            var rejection = await RejectedAsync(new CreateThing(Tenant, group), TenantRole.Owner, access);
            Assert.Equal(Write, Assert.IsType<TenantPermissionRequired>(rejection).Permission);
        }
    }

    [Fact]
    public async Task A_list_needs_the_permission_in_at_least_one_readable_group()
    {
        var access = new TestResourceGroupAccess();
        access.Select(Tenant);
        var rejection = await RejectedAsync(new ListThings(Tenant), TenantRole.Owner, access);
        Assert.Equal(Read, Assert.IsType<TenantPermissionRequired>(rejection).Permission);

        access.Grant(Tenant, new Dictionary<string, TenantRole> { [GroupB] = TenantRole.Viewer });
        Assert.Equal("handled", await AllowedAsync(new ListThings(Tenant), TenantRole.Owner, access));
    }

    [Fact]
    public async Task Production_coverage_answers_with_the_tenant_role()
    {
        var resolver = new MembershipResourceGroupAccessResolver();

        Assert.Equal("handled", await AllowedAsync(new ListThings(Tenant), TenantRole.Viewer, resolver));
        Assert.Equal("handled", await AllowedAsync(new WriteThing(Tenant, ThingInB), TenantRole.Member, resolver));
        Assert.IsType<TenantPermissionRequired>(
            await RejectedAsync(new WriteThing(Tenant, ThingInB), TenantRole.Viewer, resolver));
        Assert.IsType<TenantResourceNotFound>(
            await RejectedAsync(new WriteThing(Tenant, "missing"), TenantRole.Owner, resolver));
    }

    /// <summary>No operation falls back to the tenant role: an undeclared group-scoped operation fails closed.</summary>
    [Theory]
    [InlineData(TenantRole.Viewer)]
    [InlineData(TenantRole.Owner)]
    public async Task An_undeclared_group_scoped_operation_fails_closed(TenantRole role)
    {
        var rejection = await RejectedAsync(
            new UndeclaredWrite(Tenant),
            role,
            new MembershipResourceGroupAccessResolver());

        Assert.Equal(nameof(UndeclaredWrite), Assert.IsType<OperationAccessUndeclared>(rejection).Operation);
    }

    [Fact]
    public async Task A_list_is_denied_when_no_readable_group_grants_its_permission()
    {
        var access = new TestResourceGroupAccess();
        access.Grant(Tenant, new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Viewer });

        Assert.Equal("handled", await AllowedAsync(new ListThings(Tenant), TenantRole.Owner, access));
        var rejection = await RejectedAsync(new ListWritableThings(Tenant), TenantRole.Owner, access);
        Assert.Equal(Write, Assert.IsType<TenantPermissionRequired>(rejection).Permission);
    }

    [Fact]
    public async Task Several_targets_are_rejected_as_undeclared_access()
    {
        Assert.IsType<OperationAccessUndeclared>(
            await RejectedAsync(new AmbiguousThing(Tenant, ThingInA, GroupA), TenantRole.Owner));
    }

    [Fact]
    public async Task An_all_groups_operation_needs_the_permission_in_every_group()
    {
        Assert.Equal("handled", await AllowedAsync(new CreateGroup(Tenant), TenantRole.Member));
        Assert.Equal(
            Write,
            Assert.IsType<TenantPermissionRequired>(await RejectedAsync(new CreateGroup(Tenant), TenantRole.Viewer))
                .Permission);

        // Selected groups never cover groups that do not exist yet, even with the permission in each of them.
        var access = new TestResourceGroupAccess();
        access.Grant(
            Tenant,
            new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Owner, [GroupB] = TenantRole.Owner });
        var rejection = await RejectedAsync(new CreateGroup(Tenant), TenantRole.Owner, access);
        Assert.Equal(Write, Assert.IsType<TenantPermissionRequired>(rejection).Permission);
    }

    [Fact]
    public async Task Every_additional_target_is_checked_in_its_own_group()
    {
        var access = new TestResourceGroupAccess();
        access.Grant(
            Tenant,
            new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Member, [GroupB] = TenantRole.Admin });

        Assert.Equal(
            "handled",
            await AllowedAsync(
                new LinkThing(Tenant, ThingInA, GadgetLocator.TypeName, GadgetInB),
                TenantRole.Viewer,
                access));
        Assert.Equal(
            "handled",
            await AllowedAsync(new AttachTypedGadget(Tenant, ThingInA, GadgetInA), TenantRole.Viewer, access));
    }

    [Fact]
    public async Task A_hidden_additional_target_is_not_found_with_its_own_problem()
    {
        var access = new TestResourceGroupAccess();
        access.Grant(Tenant, new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Owner });

        foreach (var gadget in new[] { GadgetInB, "missing" })
        {
            var rejection = await RejectedAsync(
                new LinkThing(Tenant, ThingInA, GadgetLocator.TypeName, gadget),
                TenantRole.Owner,
                access);
            var notFound = Assert.IsType<TenantResourceNotFound>(rejection);
            Assert.Equal(gadget, notFound.ResourceId);
            Assert.Equal(GadgetLocator.NotFound, notFound.Problem);
        }
    }

    [Fact]
    public async Task An_additional_target_without_its_permission_is_forbidden()
    {
        var access = new TestResourceGroupAccess();
        access.Grant(
            Tenant,
            new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Member, [GroupB] = TenantRole.Member });

        // The named type maps Write to its own permission, which needs Admin.
        var named = await RejectedAsync(
            new LinkThing(Tenant, ThingInA, GadgetLocator.TypeName, GadgetInB),
            TenantRole.Owner,
            access);
        Assert.Equal(GadgetLocator.Write, Assert.IsType<TenantPermissionRequired>(named).Permission);

        // A typed target states its permission; the Viewer role in the gadget's group lacks it.
        access.Grant(
            Tenant,
            new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Member, [GroupB] = TenantRole.Viewer });
        var typed = await RejectedAsync(new AttachTypedGadget(Tenant, ThingInA, GadgetInB), TenantRole.Owner, access);
        Assert.Equal(Write, Assert.IsType<TenantPermissionRequired>(typed).Permission);
    }

    [Fact]
    public async Task The_primary_target_is_checked_before_additional_targets()
    {
        var access = new TestResourceGroupAccess();
        access.Grant(Tenant, new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Viewer });

        var rejection = await RejectedAsync(
            new LinkThing(Tenant, ThingInA, GadgetLocator.TypeName, GadgetInB),
            TenantRole.Owner,
            access);
        Assert.Equal(Write, Assert.IsType<TenantPermissionRequired>(rejection).Permission);
    }

    [Fact]
    public async Task An_unknown_target_type_is_invalid_input()
    {
        var rejection = await RejectedAsync(
            new LinkThing(Tenant, ThingInA, "test/unknown", GadgetInA),
            TenantRole.Owner);

        var invalid = Assert.IsType<RequestValidationRejected>(rejection);
        Assert.Contains("test/unknown", Assert.Single(invalid.Errors["Body.GadgetType"]));
    }

    [Fact]
    public async Task An_unregistered_target_type_the_server_chose_is_a_server_error()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RejectedAsync(
            new LinkKnownThing(Tenant, ThingInA, GadgetInA),
            TenantRole.Owner));

        Assert.Contains(LinkKnownThing.UnregisteredType, error.Message);
    }

    [Fact]
    public async Task An_unregistered_primary_type_the_server_chose_is_a_server_error()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RejectedAsync(
            new UseKnownGadget(Tenant, GadgetInA),
            TenantRole.Owner));

        Assert.Contains(UseKnownGadget.UnregisteredType, error.Message);
    }

    [Fact]
    public async Task Stored_targets_are_resolved_after_the_primary_target_and_checked()
    {
        var access = new TestResourceGroupAccess();
        access.Grant(
            Tenant,
            new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Member, [GroupB] = TenantRole.Admin });
        Assert.Equal("handled", await AllowedStoredAsync(new UnlinkThing(Tenant, ThingInA, GadgetInB), access));

        access.Grant(Tenant, new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Member });
        var hidden = await RejectedStoredAsync(new UnlinkThing(Tenant, ThingInA, GadgetInB), access);
        Assert.Equal(GadgetLocator.NotFound, Assert.IsType<TenantResourceNotFound>(hidden).Problem);

        access.Grant(
            Tenant,
            new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Member, [GroupB] = TenantRole.Member });
        var forbidden = await RejectedStoredAsync(new UnlinkThing(Tenant, ThingInA, GadgetInB), access);
        Assert.Equal(GadgetLocator.Write, Assert.IsType<TenantPermissionRequired>(forbidden).Permission);

        // A hidden primary target fails first; the resolver never runs for it.
        access.Grant(Tenant, new Dictionary<string, TenantRole> { [GroupB] = TenantRole.Owner });
        var primary = await RejectedStoredAsync(new UnlinkThing(Tenant, ThingInA, "resolver-must-not-run"), access);
        Assert.Equal(
            TenantAuthorizationPipeline.ThingLocator.NotFound,
            Assert.IsType<TenantResourceNotFound>(primary).Problem);
    }

    [Fact]
    public async Task A_resource_whose_type_the_request_names_is_authorized_in_its_group()
    {
        var access = new TestResourceGroupAccess();
        access.Grant(Tenant, new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Member });

        Assert.Equal(
            "handled",
            await AllowedAsync(
                new UseNamedGadget(Tenant, GadgetLocator.TypeName, GadgetInA),
                TenantRole.Owner,
                access));

        foreach (var gadget in new[] { GadgetInB, "missing" })
        {
            var hidden = await RejectedAsync(
                new UseNamedGadget(Tenant, GadgetLocator.TypeName, gadget),
                TenantRole.Owner,
                access);
            var notFound = Assert.IsType<TenantResourceNotFound>(hidden);
            Assert.Equal(gadget, notFound.ResourceId);
            Assert.Equal(GadgetLocator.NotFound, notFound.Problem);
        }

        // The operation's own permission is checked in the named resource's group.
        access.Grant(Tenant, new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Viewer });
        var forbidden = await RejectedAsync(
            new UseNamedGadget(Tenant, GadgetLocator.TypeName, GadgetInA),
            TenantRole.Owner,
            access);
        Assert.Equal(Write, Assert.IsType<TenantPermissionRequired>(forbidden).Permission);
    }

    [Fact]
    public async Task An_unknown_primary_resource_type_is_invalid_input_keyed_by_its_field()
    {
        var rejection = await RejectedAsync(new UseNamedGadget(Tenant, "test/unknown", GadgetInA), TenantRole.Owner);

        var invalid = Assert.IsType<RequestValidationRejected>(rejection);
        Assert.Contains("test/unknown", Assert.Single(invalid.Errors["Body.ResourceType"]));
    }

    [Fact]
    public void A_named_primary_target_is_one_declaration()
    {
        Assert.Equal(
            new ResourceGroupDeclaration(ResourceGroupDeclarationKind.NamedResource),
            Assert.Single(ResourceGroupDeclarations.Of(typeof(UseNamedGadget))));
        Assert.Null(OperationAccess.Validate(typeof(UseNamedGadget), Catalog));
        Assert.Contains("several resource-group targets", OperationAccess.Validate(typeof(NamedAndCreate), Catalog));
    }

    /// <summary>A membership of selected groups only has no tenant-wide role: group roles still decide.</summary>
    [Fact]
    public async Task A_group_only_member_holds_group_permissions_and_no_tenant_permission()
    {
        var access = new TestResourceGroupAccess();
        access.Grant(Tenant, new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Owner });

        Assert.Equal("handled", await AllowedAsync(new WriteThing(Tenant, ThingInA), null, access));
        Assert.Equal("handled", await AllowedAsync(new ListThings(Tenant), null, access));
        Assert.Equal(
            Manage,
            Assert.IsType<TenantPermissionRequired>(await RejectedAsync(new ManageThings(Tenant), null, access))
                .Permission);
        Assert.Equal(
            Write,
            Assert.IsType<TenantPermissionRequired>(await RejectedAsync(new CreateGroup(Tenant), null, access))
                .Permission);

        // The production resolver gives a membership without any role no group at all.
        var production = new MembershipResourceGroupAccessResolver();
        Assert.Equal(
            Read,
            Assert.IsType<TenantPermissionRequired>(await RejectedAsync(new ListThings(Tenant), null, production))
                .Permission);
        Assert.IsType<TenantResourceNotFound>(await RejectedAsync(new ReadThing(Tenant, ThingInA), null, production));
    }

    [Fact]
    public async Task A_resource_of_two_groups_is_not_found_when_either_group_is_hidden()
    {
        var access = new TestResourceGroupAccess();
        foreach (var visible in new[] { GroupA, GroupB })
        {
            access.Grant(Tenant, new Dictionary<string, TenantRole> { [visible] = TenantRole.Owner });

            var rejection = await RejectedAsync(new WriteLink(Tenant, LinkLocator.AToB), TenantRole.Owner, access);

            var notFound = Assert.IsType<TenantResourceNotFound>(rejection);
            Assert.Equal(LinkLocator.AToB, notFound.ResourceId);
            Assert.Equal(LinkLocator.NotFound, notFound.Problem);
        }
    }

    [Fact]
    public async Task A_resource_of_two_groups_needs_the_permission_in_both()
    {
        var access = new TestResourceGroupAccess();
        access.Grant(
            Tenant,
            new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Member, [GroupB] = TenantRole.Viewer });
        Assert.Equal("handled", await AllowedAsync(new ReadLink(Tenant, LinkLocator.AToB), TenantRole.Owner, access));
        var rejection = await RejectedAsync(new WriteLink(Tenant, LinkLocator.AToB), TenantRole.Owner, access);
        Assert.Equal(Write, Assert.IsType<TenantPermissionRequired>(rejection).Permission);

        access.Grant(
            Tenant,
            new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Member, [GroupB] = TenantRole.Member });
        Assert.Equal("handled", await AllowedAsync(new WriteLink(Tenant, LinkLocator.AToB), TenantRole.Owner, access));
    }

    [Fact]
    public async Task A_resource_whose_groups_are_one_group_needs_only_that_group()
    {
        var access = new TestResourceGroupAccess();
        access.Grant(Tenant, new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Member });
        Assert.Equal("handled", await AllowedAsync(new WriteLink(Tenant, LinkLocator.AToA), TenantRole.Owner, access));

        access.Grant(
            Tenant,
            new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Viewer, [GroupB] = TenantRole.Owner });
        var rejection = await RejectedAsync(new WriteLink(Tenant, LinkLocator.AToA), TenantRole.Owner, access);
        Assert.Equal(Write, Assert.IsType<TenantPermissionRequired>(rejection).Permission);
    }

    [Fact]
    public async Task A_resource_whose_locator_returns_no_group_is_not_found()
    {
        var rejection = await RejectedAsync(new WriteLink(Tenant, LinkLocator.WithoutGroups), TenantRole.Owner);

        Assert.Equal(LinkLocator.NotFound, Assert.IsType<TenantResourceNotFound>(rejection).Problem);
    }

    [Fact]
    public async Task A_resource_of_two_groups_as_an_additional_target_needs_the_permission_in_both()
    {
        var access = new TestResourceGroupAccess();
        access.Grant(
            Tenant,
            new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Member, [GroupB] = TenantRole.Viewer });
        var forbidden = await RejectedAsync(
            new AttachLink(Tenant, ThingInA, LinkLocator.AToB),
            TenantRole.Owner,
            access);
        Assert.Equal(Write, Assert.IsType<TenantPermissionRequired>(forbidden).Permission);

        access.Grant(Tenant, new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Member });
        var hidden = await RejectedAsync(new AttachLink(Tenant, ThingInA, LinkLocator.AToB), TenantRole.Owner, access);
        Assert.Equal(LinkLocator.NotFound, Assert.IsType<TenantResourceNotFound>(hidden).Problem);

        access.Grant(
            Tenant,
            new Dictionary<string, TenantRole> { [GroupA] = TenantRole.Member, [GroupB] = TenantRole.Member });
        Assert.Equal(
            "handled",
            await AllowedAsync(new AttachLink(Tenant, ThingInA, LinkLocator.AToB), TenantRole.Owner, access));
    }

    [Fact]
    public async Task The_single_group_view_of_a_resource_of_two_groups_is_its_primary_group()
    {
        var services = new ServiceCollection();
        services.AddMultiGroupResourceLocator<Link, LinkLocator>(LinkLocator.NotFound);
        var registration = Assert.IsType<ResourceGroupLocatorRegistration>(
            Assert.Single(services, descriptor => descriptor.ServiceType == typeof(ResourceGroupLocatorRegistration))
                .ImplementationInstance);
        var provider = services.BuildServiceProvider().CreateScope().ServiceProvider;
        var every = TenantReadScope.AllGroups(Tenant);

        Assert.Equal(GroupA, await registration.Locate(provider, every, LinkLocator.AToB, CancellationToken.None));
        Assert.Equal(
            [GroupA, GroupB],
            await registration.LocateGroupsAsync(provider, every, LinkLocator.AToB, CancellationToken.None));
        Assert.Null(await registration.Locate(provider, every, LinkLocator.WithoutGroups, CancellationToken.None));
        Assert.Null(
            await registration.LocateGroupsAsync(
                provider,
                TenantReadScope.SelectedGroups(Tenant, [GroupA]),
                LinkLocator.AToB,
                CancellationToken.None));
    }

    [Fact]
    public void A_resource_type_registers_exactly_one_kind_of_locator()
    {
        var single = new ServiceCollection();
        single.AddResourceGroupLocator<TenantAuthorizationPipeline.Thing, TenantAuthorizationPipeline.ThingLocator>(
            TenantAuthorizationPipeline.ThingLocator.NotFound);
        single.AddResourceGroupLocator<TenantAuthorizationPipeline.Thing, TenantAuthorizationPipeline.ThingLocator>(
            TenantAuthorizationPipeline.ThingLocator.NotFound);
        var multi = new ServiceCollection();
        multi.AddMultiGroupResourceLocator<Link, LinkLocator>(LinkLocator.NotFound);
        multi.AddMultiGroupResourceLocator<Link, LinkLocator>(LinkLocator.NotFound);

        Assert.Single(single, descriptor => descriptor.ServiceType == typeof(ResourceGroupLocatorRegistration));
        Assert.Single(multi, descriptor => descriptor.ServiceType == typeof(ResourceGroupLocatorRegistration));
        Assert.Contains(
            "already has a multi-group",
            Assert.Throws<InvalidOperationException>(() =>
                    multi.AddResourceGroupLocator<Link, SingleGroupLinkLocator>(LinkLocator.NotFound))
                .Message);
        Assert.Contains(
            "already has a single-group",
            Assert.Throws<InvalidOperationException>(() =>
                    single.AddMultiGroupResourceLocator<TenantAuthorizationPipeline.Thing, MultiGroupThingLocator>(
                        TenantAuthorizationPipeline.ThingLocator.NotFound))
                .Message);
    }

    private static async Task<string> AllowedStoredAsync(UnlinkThing request, IResourceGroupAccessResolver resolver)
    {
        var result = await StoredBehavior(resolver).Handle(request, Handled, CancellationToken.None);
        return result.Match(value => value, rejected => rejected.Reason.ToString()!);
    }

    private static async Task<IMediatorRejection> RejectedStoredAsync(
        UnlinkThing request,
        IResourceGroupAccessResolver resolver)
    {
        var result = await StoredBehavior(resolver).Handle(request, MustNotRun, CancellationToken.None);
        return result switch
        {
            string value => throw new XunitException($"Expected a pipeline rejection, but received '{value}'."),
            PipelineRejected rejected => rejected.Reason,
        };
    }

    private static TenantAuthorizationBehavior<UnlinkThing, string>
        StoredBehavior(IResourceGroupAccessResolver resolver) => TenantAuthorizationPipeline.Create<UnlinkThing>(
        Catalog,
        new TenantContextAccessor
            { Current = new TenantContext(Tenant, "Tenant 1", TenantRole.Owner, ResourceGroupRoles.None) },
        new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([], "test")) },
        },
        resolver,
        Groups,
        [services => services.AddStoredResourceTargets<UnlinkThing, UnlinkThingTargets>()]);

    private static async Task<string> AllowedAsync<TRequest>(
        TRequest request,
        TenantRole? role,
        IResourceGroupAccessResolver? resolver = null)
        where TRequest : IMediatorRequest<string>
    {
        var result = await Behavior<TRequest>(role, resolver).Handle(request, Handled, CancellationToken.None);
        return result.Match(value => value, rejected => rejected.Reason.ToString()!);
    }

    private static async Task<IMediatorRejection> RejectedAsync<TRequest>(
        TRequest request,
        TenantRole? role,
        IResourceGroupAccessResolver? resolver = null)
        where TRequest : IMediatorRequest<string>
    {
        var result = await Behavior<TRequest>(role, resolver).Handle(request, MustNotRun, CancellationToken.None);
        return result switch
        {
            string value => throw new XunitException($"Expected a pipeline rejection, but received '{value}'."),
            PipelineRejected rejected => rejected.Reason,
        };
    }

    private static TenantAuthorizationBehavior<TRequest, string> Behavior<TRequest>(
        TenantRole? role,
        IResourceGroupAccessResolver? resolver)
        where TRequest : IMediatorRequest<string> => TenantAuthorizationPipeline.Create<TRequest>(
        Catalog,
        new TenantContextAccessor { Current = new TenantContext(Tenant, "Tenant 1", role, ResourceGroupRoles.None) },
        new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([], "test")) },
        },
        resolver,
        Groups);

    private static IReadOnlyDictionary<string, string> Groups { get; } = new Dictionary<string, string>
    {
        [ThingInA] = GroupA,
        [ThingInB] = GroupB,
        [GadgetInA] = GroupA,
        [GadgetInB] = GroupB,
    };

    private static Task<MediatorResult<string>> Handled() => Task.FromResult<MediatorResult<string>>("handled");

    private static Task<MediatorResult<string>> MustNotRun() => throw new XunitException("Handler must not execute.");

    [RequiresTenantPermission(Read)]
    private sealed record ReadThing(
        string TenantId,
        string ThingId
    ) : IMediatorRequest<string>, ITenantResourceOperation<TenantAuthorizationPipeline.Thing>
    {
        string ITenantResourceOperation<TenantAuthorizationPipeline.Thing>.ResourceId => ThingId;
    }

    [RequiresTenantPermission(Write)]
    private sealed record WriteThing(
        string TenantId,
        string ThingId
    ) : IMediatorRequest<string>, ITenantResourceOperation<TenantAuthorizationPipeline.Thing>
    {
        string ITenantResourceOperation<TenantAuthorizationPipeline.Thing>.ResourceId => ThingId;
    }

    [RequiresTenantPermission(Read)]
    private sealed record ReadLink(
        string TenantId,
        string Id
    ) : IMediatorRequest<string>, ITenantResourceByIdOperation<Link>;

    [RequiresTenantPermission(Write)]
    private sealed record WriteLink(
        string TenantId,
        string Id
    ) : IMediatorRequest<string>, ITenantResourceByIdOperation<Link>;

    [RequiresTenantPermission(Write)]
    private sealed record AttachLink(
        string TenantId,
        string Id,
        string LinkId
    ) : IMediatorRequest<string>, ITenantResourceByIdOperation<TenantAuthorizationPipeline.Thing>,
        ITenantMultiResourceOperation
    {
        public IEnumerable<ResourceTarget> AdditionalTargets => [ResourceTarget.Of<Link>(LinkId, Write)];
    }

    private sealed class SingleGroupLinkLocator : IResourceGroupLocator<Link>
    {
        public Task<string?> LocateAsync(
            TenantReadScope scope,
            string resourceId,
            CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    }

    private sealed class MultiGroupThingLocator : IMultiGroupResourceLocator<TenantAuthorizationPipeline.Thing>
    {
        public Task<IReadOnlyList<string>?> LocateAsync(
            TenantReadScope scope,
            string resourceId,
            CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>?>(null);
    }

    [RequiresTenantPermission(Write)]
    private sealed record CreateThing(
        string TenantId,
        string ResourceGroupId
    ) : IMediatorRequest<string>, ITenantResourceGroupTarget;

    [RequiresTenantPermission(Read)]
    private sealed record ListThings(
        string TenantId
    ) : IMediatorRequest<string>, ITenantReadScopedOperation;

    [RequiresTenantPermission(Write)]
    private sealed record ListWritableThings(
        string TenantId
    ) : IMediatorRequest<string>, ITenantReadScopedOperation;

    [RequiresTenantPermission(Write)]
    private sealed record UndeclaredWrite(
        string TenantId
    ) : IMediatorRequest<string>, ITenantOperation;

    [RequiresTenantPermission(Write)]
    private sealed record AmbiguousThing(
        string TenantId,
        string ThingId,
        string ResourceGroupId
    ) : IMediatorRequest<string>, ITenantResourceOperation<TenantAuthorizationPipeline.Thing>,
        ITenantResourceGroupTarget
    {
        string ITenantResourceOperation<TenantAuthorizationPipeline.Thing>.ResourceId => ThingId;
    }

    [RequiresTenantPermission(Write)]
    private sealed record CreateGroup(
        string TenantId
    ) : IMediatorRequest<string>, ITenantAllResourceGroupsOperation;

    [RequiresTenantPermission(Manage)]
    private sealed record ManageThings(
        string TenantId
    ) : IMediatorRequest<string>, ITenantOperation;

    /// <summary>The primary resource's type comes from the body, like the source of a backup policy.</summary>
    [RequiresTenantPermission(Write)]
    private sealed record UseNamedGadget(
        string TenantId,
        string ResourceType,
        string ResourceId
    ) : IMediatorRequest<string>, ITenantNamedResourceOperation
    {
        public string ResourceTypeField => "Body.ResourceType";
    }

    /// <summary>The server fixes the primary type, like a feature naming another feature's type it cannot reference.</summary>
    [RequiresTenantPermission(Write)]
    private sealed record UseKnownGadget(
        string TenantId,
        string ResourceId
    ) : IMediatorRequest<string>, ITenantNamedResourceOperation
    {
        public const string UnregisteredType = "test/unregistered-primary";

        public string ResourceType => UnregisteredType;

        public string? ResourceTypeField => null;
    }

    [RequiresTenantPermission(Write)]
    private sealed record NamedAndCreate(
        string TenantId,
        string ResourceType,
        string ResourceId,
        string ResourceGroupId
    ) : IMediatorRequest<string>, ITenantNamedResourceOperation, ITenantResourceGroupTarget
    {
        public string ResourceTypeField => "Body.ResourceType";
    }

    /// <summary>The second resource's type and ID come from the body, like a secret consumer.</summary>
    [RequiresTenantPermission(Write)]
    private sealed record LinkThing(
        string TenantId,
        string Id,
        string GadgetType,
        string GadgetId
    ) : IMediatorRequest<string>, ITenantResourceByIdOperation<TenantAuthorizationPipeline.Thing>,
        ITenantMultiResourceOperation
    {
        public IEnumerable<ResourceTarget> AdditionalTargets =>
            [ResourceTarget.Named(GadgetType, GadgetId, ResourceAccess.Write, "Body.GadgetType")];
    }

    /// <summary>The server fixes the second resource's type, like a connection a web service starts to use.</summary>
    [RequiresTenantPermission(Write)]
    private sealed record LinkKnownThing(
        string TenantId,
        string Id,
        string GadgetId
    ) : IMediatorRequest<string>, ITenantResourceByIdOperation<TenantAuthorizationPipeline.Thing>,
        ITenantMultiResourceOperation
    {
        public const string UnregisteredType = "test/unregistered-target";

        public IEnumerable<ResourceTarget> AdditionalTargets =>
            [ResourceTarget.KnownNamed(UnregisteredType, GadgetId, ResourceAccess.Write)];
    }

    [RequiresTenantPermission(Write)]
    private sealed record AttachTypedGadget(
        string TenantId,
        string Id,
        string GadgetId
    ) : IMediatorRequest<string>, ITenantResourceByIdOperation<TenantAuthorizationPipeline.Thing>,
        ITenantMultiResourceOperation
    {
        public IEnumerable<ResourceTarget> AdditionalTargets =>
            [ResourceTarget.Of<TenantAuthorizationPipeline.Gadget>(GadgetId, Write)];
    }

    /// <summary>The linked gadget is stored with the thing; here the request carries it for the test resolver.</summary>
    [RequiresTenantPermission(Write)]
    private sealed record UnlinkThing(
        string TenantId,
        string Id,
        string StoredGadgetId
    ) : IMediatorRequest<string>, ITenantResourceByIdOperation<TenantAuthorizationPipeline.Thing>,
        ITenantStoredTargetsOperation;

    private sealed class UnlinkThingTargets : IStoredResourceTargets<UnlinkThing>
    {
        public Task<IReadOnlyList<ResourceTarget>>
            ResolveAsync(UnlinkThing operation, CancellationToken cancellationToken) =>
            operation.StoredGadgetId == "resolver-must-not-run"
                ? throw new XunitException("The resolver must not run before the primary target passed.")
                : Task.FromResult<IReadOnlyList<ResourceTarget>>(
                [
                    ResourceTarget.KnownNamed(
                        TenantAuthorizationPipeline.GadgetLocator.TypeName,
                        operation.StoredGadgetId,
                        ResourceAccess.Write),
                ]);
    }
}
