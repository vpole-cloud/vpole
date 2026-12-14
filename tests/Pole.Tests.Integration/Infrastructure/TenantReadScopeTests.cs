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

    private static readonly TenantPermissionCatalog Catalog = new(
    [
        new TenantPermissionSet(
            "pole/things",
            [
                new TenantPermission(Read, TenantPermissionScope.ResourceGroup, TenantRole.Viewer),
                new TenantPermission(Write, TenantPermissionScope.ResourceGroup, TenantRole.Member),
                new TenantPermission(Manage, TenantPermissionScope.Tenant, TenantRole.Viewer),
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
        var viewer = Evaluator(TenantRole.Viewer, new TenantWideResourceGroupAccessResolver());
        var member = Evaluator(TenantRole.Member, new TenantWideResourceGroupAccessResolver());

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
        var tenantWide = Evaluator(TenantRole.Owner, new TenantWideResourceGroupAccessResolver());

        Assert.True(owner.Has(Manage));
        Assert.False(owner.Has(Manage, "a"));
        Assert.False(tenantWide.Has(Manage, "any-group"));
        Assert.True(owner.Has(Write, "a"));
    }

    [Fact]
    public void A_list_permission_needs_one_readable_group_whose_role_grants_it()
    {
        var resolver = new TestResourceGroupAccess();
        var owner = Evaluator(TenantRole.Owner, resolver);
        var production = Evaluator(TenantRole.Viewer, new TenantWideResourceGroupAccessResolver());

        Assert.True(production.HasInAnyResourceGroup(Read));
        Assert.False(production.HasInAnyResourceGroup(Write));
        Assert.False(production.HasInAnyResourceGroup(Manage));

        resolver.Select(Tenant);
        Assert.False(owner.HasInAnyResourceGroup(Read));

        resolver.Grant(
            Tenant,
            new Dictionary<string, TenantRole> { ["a"] = TenantRole.Viewer, ["b"] = TenantRole.Member });
        Assert.True(owner.HasInAnyResourceGroup(Write));
        Assert.False(owner.HasInAnyResourceGroup(Manage));
        Assert.False(owner.HasInAnyResourceGroup("pole/things.unknown"));
    }

    [Fact]
    public void Without_an_active_tenant_there_is_no_scope_and_no_group_permission()
    {
        var evaluator = new TenantPermissionEvaluator(
            new TenantContextAccessor(),
            Catalog,
            new TenantWideResourceGroupAccessResolver());

        Assert.Throws<InvalidOperationException>(() => evaluator.ReadScope);
        Assert.False(evaluator.Has(Read, "a"));
        Assert.False(evaluator.HasInAnyResourceGroup(Read));
    }

    private static TenantPermissionEvaluator Evaluator(TenantRole role, IResourceGroupAccessResolver resolver) => new(
        new TenantContextAccessor { Current = new TenantContext(Tenant, "Tenant", role) },
        Catalog,
        resolver);
}
