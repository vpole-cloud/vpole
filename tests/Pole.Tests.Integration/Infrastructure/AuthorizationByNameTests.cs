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

/// <summary>The pipeline's check for a command that names its resource, or the group of a new one.</summary>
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
            new Dictionary<string, string> { ["thing-a"] = GroupA, ["thing-b"] = GroupB },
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

    private sealed record ThingAutomation(
        ResourceCommandTarget Target
    ) : AutomationActor
    {
        public override bool Covers(ResourceCommandTarget target) => target == Target;
    }
}
