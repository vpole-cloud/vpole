// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Xunit;

namespace Pole.Tests.Integration.Infrastructure;

public sealed class TenantReadScopeTests
{
    private const string Tenant = "tenant";
    private const string Read = "pole/things.read";
    private const string Write = "pole/things.write";
    private const string Manage = "pole/things.manage";
    private const string Browse = "pole/things.browse";

    private static readonly TenantPermissionCatalog Catalog = new(
    [
        new TenantPermissionSet(
            "pole/things",
            [
                new TenantPermission(Read, TenantPermissionScope.ResourceGroup, TenantRole.Viewer),
                new TenantPermission(Write, TenantPermissionScope.ResourceGroup, TenantRole.Member),
                new TenantPermission(Manage, TenantPermissionScope.Tenant, TenantRole.Viewer),
                new TenantPermission(Browse, TenantPermissionScope.AnyMember, TenantRole.Viewer),
            ]),
    ]);

    [Fact]
    public void Narrowing_all_groups_selects_only_the_requested_group()
    {
        var scope = TenantReadScope.AllGroups(Tenant).Narrow("a");

        Assert.Equal(TenantReadScope.SelectedGroups(Tenant, ["a"]), scope);
        Assert.True(scope.Includes("a"));
        Assert.False(scope.Includes("b"));
    }

    [Fact]
    public void Narrowing_never_widens_a_selection()
    {
        var scope = TenantReadScope.SelectedGroups(Tenant, ["a", "b"]);

        Assert.Equal(TenantReadScope.SelectedGroups(Tenant, ["b"]), scope.Narrow("b"));
        Assert.Equal(TenantReadScope.SelectedGroups(Tenant, []), scope.Narrow("hidden"));
        Assert.Equal(TenantReadScope.SelectedGroups(Tenant, []), scope.Narrow("hidden").Narrow("a"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void A_blank_request_keeps_the_scope(string? requested)
    {
        Assert.Equal(TenantReadScope.AllGroups(Tenant), TenantReadScope.AllGroups(Tenant).Narrow(requested));
        Assert.Equal(
            TenantReadScope.SelectedGroups(Tenant, []),
            TenantReadScope.SelectedGroups(Tenant, []).Narrow(requested));
    }

    [Fact]
    public void An_empty_selection_includes_no_group()
    {
        var scope = TenantReadScope.SelectedGroups(Tenant, []);

        Assert.IsType<SelectedResourceGroups>(scope.Groups.Value);
        Assert.False(scope.Includes("a"));
    }

    [Fact]
    public void Scopes_require_a_tenant_and_nonblank_groups()
    {
        Assert.ThrowsAny<ArgumentException>(() => TenantReadScope.AllGroups(" "));
        Assert.ThrowsAny<ArgumentException>(() => TenantReadScope.SelectedGroups(Tenant, ["a", " "]));
    }

    [Fact]
    public void Production_membership_covers_every_group_with_its_tenant_role()
    {
        var viewer = Evaluator(TenantRole.Viewer, new MembershipResourceGroupAccessResolver());
        var member = Evaluator(TenantRole.Member, new MembershipResourceGroupAccessResolver());

        Assert.Equal(TenantReadScope.AllGroups(Tenant), viewer.ReadScope);
        Assert.True(viewer.Has(Read, "any-group"));
        Assert.False(viewer.Has(Write, "any-group"));
        Assert.True(member.Has(Write, "any-group"));
        Assert.Equal(member.Has(Write), member.Has(Write, "any-group"));
    }

    [Fact]
    public void Group_permissions_require_the_group_and_the_role_grant()
    {
        var resolver = new TestResourceGroupAccess();
        resolver.Select(Tenant, "a");
        var member = Evaluator(TenantRole.Member, resolver);
        var viewer = Evaluator(TenantRole.Viewer, resolver);

        Assert.Equal(TenantReadScope.SelectedGroups(Tenant, ["a"]), member.ReadScope);
        Assert.True(member.Has(Write, "a"));
        Assert.False(member.Has(Write, "b"));
        Assert.False(viewer.Has(Write, "a"));
        Assert.False(member.Has("pole/things.unknown", "a"));
        Assert.False(member.Has(Write, " "));
    }

    [Fact]
    public void Each_covered_group_answers_with_its_own_role()
    {
        var resolver = new TestResourceGroupAccess();
        resolver.Grant(
            Tenant,
            new Dictionary<string, TenantRole> { ["a"] = TenantRole.Viewer, ["b"] = TenantRole.Member });
        var evaluator = Evaluator(TenantRole.Member, resolver);

        Assert.Equal(TenantReadScope.SelectedGroups(Tenant, ["a", "b"]), evaluator.ReadScope);
        Assert.True(evaluator.Has(Read, "a"));
        Assert.False(evaluator.Has(Write, "a"));
        Assert.True(evaluator.Has(Write, "b"));
        Assert.False(evaluator.Has(Read, "c"));
        Assert.True(evaluator.Has(Write));
    }

    [Fact]
    public void A_tenant_scoped_permission_is_never_granted_per_group()
    {
        var resolver = new TestResourceGroupAccess();
        resolver.Grant(Tenant, new Dictionary<string, TenantRole> { ["a"] = TenantRole.Owner });
        var owner = Evaluator(TenantRole.Owner, resolver);
        var tenantWide = Evaluator(TenantRole.Owner, new MembershipResourceGroupAccessResolver());

        Assert.True(owner.Has(Manage));
        Assert.False(owner.Has(Manage, "a"));
        Assert.False(tenantWide.Has(Manage, "any-group"));
        Assert.True(owner.Has(Write, "a"));
    }

    [Fact]
    public void A_permission_scope_keeps_only_the_readable_groups_whose_role_grants_it()
    {
        var resolver = new TestResourceGroupAccess();
        var owner = Evaluator(TenantRole.Owner, resolver);
        var production = Evaluator(TenantRole.Viewer, new MembershipResourceGroupAccessResolver());

        Assert.Equal(TenantReadScope.AllGroups(Tenant), production.ReadScopeFor(Read));
        Assert.True(production.ReadScopeFor(Write).IsEmpty);
        Assert.True(production.ReadScopeFor(Manage).IsEmpty);

        resolver.Select(Tenant);
        Assert.True(owner.ReadScopeFor(Read).IsEmpty);

        // A group-only Viewer role reads group a but must not widen a list guarded by the Member permission.
        resolver.Grant(
            Tenant,
            new Dictionary<string, TenantRole> { ["a"] = TenantRole.Viewer, ["b"] = TenantRole.Member });
        Assert.Equal(TenantReadScope.SelectedGroups(Tenant, ["a", "b"]), owner.ReadScopeFor(Read));
        Assert.Equal(TenantReadScope.SelectedGroups(Tenant, ["b"]), owner.ReadScopeFor(Write));
        Assert.Equal(TenantReadScope.SelectedGroups(Tenant, ["a", "b"]), owner.ReadScope);
        Assert.True(owner.ReadScopeFor(Manage).IsEmpty);
        Assert.True(owner.ReadScopeFor("pole/things.unknown").IsEmpty);
    }

    [Fact]
    public void Without_an_active_tenant_there_is_no_scope_and_no_group_permission()
    {
        var evaluator = new TenantPermissionEvaluator(
            new TenantContextAccessor(),
            Catalog,
            new MembershipResourceGroupAccessResolver());

        Assert.Throws<InvalidOperationException>(() => evaluator.ReadScope);
        Assert.False(evaluator.Has(Read, "a"));
        Assert.Throws<InvalidOperationException>(() => evaluator.ReadScopeFor(Read));
    }

    /// <summary>The higher of the tenant-wide and the group role decides, and a group role never reaches another group.</summary>
    [Theory]
    [InlineData(null, null, null)]
    [InlineData(null, TenantRole.Viewer, TenantRole.Viewer)]
    [InlineData(null, TenantRole.Admin, TenantRole.Admin)]
    [InlineData(TenantRole.Viewer, null, TenantRole.Viewer)]
    [InlineData(TenantRole.Viewer, TenantRole.Admin, TenantRole.Admin)]
    [InlineData(TenantRole.Admin, TenantRole.Viewer, TenantRole.Admin)]
    [InlineData(TenantRole.Owner, TenantRole.Admin, TenantRole.Owner)]
    public void A_group_role_adds_to_the_tenant_wide_role(
        TenantRole? tenantWide,
        TenantRole? assigned,
        TenantRole? expected)
    {
        var resolver = new MembershipResourceGroupAccessResolver();
        var roles = assigned is { } role
            ? new ResourceGroupRoles([KeyValuePair.Create("a", role)])
            : ResourceGroupRoles.None;
        var context = new TenantContext(Tenant, "Tenant", tenantWide, roles);

        Assert.Equal(expected, resolver.RoleIn(context, "a"));
        Assert.Equal(tenantWide, resolver.RoleIn(context, "b"));
        Assert.Equal(
            tenantWide is not null
                ? AllResourceGroups.Instance
                : new SelectedResourceGroups(assigned is null ? [] : ["a"]),
            resolver.ReadableGroups(context));
    }

    [Fact]
    public void A_stored_group_role_selects_the_groups_whose_role_grants_the_permission()
    {
        var evaluator = new TenantPermissionEvaluator(
            new TenantContextAccessor
            {
                Current = new TenantContext(
                    Tenant,
                    "Tenant",
                    TenantRole.Viewer,
                    new ResourceGroupRoles([KeyValuePair.Create("a", TenantRole.Member)])),
            },
            Catalog,
            new MembershipResourceGroupAccessResolver());

        Assert.Equal(TenantReadScope.AllGroups(Tenant), evaluator.ReadScopeFor(Read));
        Assert.Equal(TenantReadScope.SelectedGroups(Tenant, ["a"]), evaluator.ReadScopeFor(Write));
        Assert.True(evaluator.Has(Write, "a"));
        Assert.False(evaluator.Has(Write, "b"));
        Assert.False(evaluator.Has(Write));
    }

    [Fact]
    public void Any_member_permission_needs_a_membership_but_no_tenant_wide_role()
    {
        var accessor = new TenantContextAccessor();
        var evaluator = new TenantPermissionEvaluator(accessor, Catalog, new MembershipResourceGroupAccessResolver());
        Assert.False(evaluator.Has(Browse));

        accessor.Current = new TenantContext(
            Tenant,
            "Tenant",
            null,
            new ResourceGroupRoles([KeyValuePair.Create("a", TenantRole.Admin)]));

        Assert.True(evaluator.Has(Browse));
        Assert.False(evaluator.Has(Manage));
        Assert.False(evaluator.Has(Browse, "a"));
        Assert.True(evaluator.ReadScopeFor(Browse).IsEmpty);
    }

    [Fact]
    public void Group_roles_exclude_owner_and_blank_groups()
    {
        Assert.Throws<ArgumentException>(() => new ResourceGroupRoles([KeyValuePair.Create("a", TenantRole.Owner)]));
        Assert.Throws<ArgumentException>(() => new ResourceGroupRoles([KeyValuePair.Create(" ", TenantRole.Viewer)]));
    }

    private static TenantPermissionEvaluator Evaluator(TenantRole role, IResourceGroupAccessResolver resolver) => new(
        new TenantContextAccessor { Current = new TenantContext(Tenant, "Tenant", role, ResourceGroupRoles.None) },
        Catalog,
        resolver);
}
