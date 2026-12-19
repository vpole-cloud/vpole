// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Xunit;

namespace Pole.Tests.Integration.Infrastructure;

public sealed class TenantPermissionCatalogTests
{
    [Fact]
    public void BuiltInRolesArePermissionSetsDerivedFromDefaultRoles()
    {
        var catalog = new TenantPermissionCatalog(
        [
            Set(
                "pole/things",
                Permission("pole/things.read", TenantRole.Viewer),
                Permission("pole/things.write", TenantRole.Member),
                Permission("pole/things.credentials.read", TenantRole.Admin),
                Permission("pole/things.owners.manage", TenantRole.Owner)),
        ]);

        Assert.Equal(["pole/things.read"], catalog.PermissionsOf(TenantRole.Viewer).Order());
        Assert.Equal(["pole/things.read", "pole/things.write"], catalog.PermissionsOf(TenantRole.Member).Order());
        Assert.Equal(
            ["pole/things.credentials.read", "pole/things.read", "pole/things.write"],
            catalog.PermissionsOf(TenantRole.Admin).Order());
        Assert.Equal(4, catalog.PermissionsOf(TenantRole.Owner).Count);
        Assert.False(catalog.Grants(TenantRole.Owner, "pole/things.unknown"));
    }

    [Fact]
    public void DuplicatePermissionIdsPreventStartup()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new TenantPermissionCatalog(
        [
            Set("pole/things", Permission("pole/things.read"), Permission("pole/things.read")),
        ]));

        Assert.Contains("'pole/things.read' is declared more than once", error.Message);
    }

    [Fact]
    public void APermissionOutsideItsOwnersNamespacePreventsStartup()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new TenantPermissionCatalog(
        [
            Set("pole/things", Permission("pole/things.read")),
            Set("pole/other", Permission("pole/things.write")),
        ]));

        Assert.Contains("'pole/things.write' is outside its owner's namespace 'pole/other'", error.Message);
    }

    [Fact]
    public void ANamespaceOwnedTwicePreventsStartup()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new TenantPermissionCatalog(
        [
            Set("pole/things", Permission("pole/things.read")),
            Set("pole/things", Permission("pole/things.write")),
        ]));

        Assert.Contains("'pole/things' is declared by more than one owner", error.Message);
    }

    [Theory]
    [InlineData("pole/things", "pole/things")]
    [InlineData("pole/things", "pole/things.Read")]
    [InlineData("pole/things", "things.read")]
    [InlineData("Pole/Things", "Pole/Things.read")]
    public void MalformedIdentifiersPreventStartup(string ns, string id)
    {
        Assert.Throws<InvalidOperationException>(() => new TenantPermissionCatalog([Set(ns, Permission(id))]));
    }

    /// <summary>Any membership holds it, so a higher default role would promise a check that never runs.</summary>
    [Fact]
    public void AnAnyMemberPermissionWithAHigherRolePreventsStartup()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new TenantPermissionCatalog(
        [
            Set(
                "pole/things",
                new TenantPermission("pole/things.read", TenantPermissionScope.AnyMember, TenantRole.Member)),
        ]));

        Assert.Contains("'pole/things.read' belongs to any member", error.Message);
    }

    [Fact]
    public void ANamespaceWithoutPermissionsPreventsStartup()
    {
        Assert.Throws<InvalidOperationException>(() => new TenantPermissionCatalog([Set("pole/things")]));
    }

    private static TenantPermissionSet Set(string ns, params TenantPermission[] permissions) => new(ns, permissions);

    private static TenantPermission Permission(string id, TenantRole role = TenantRole.Viewer) =>
        new(id, TenantPermissionScope.ResourceGroup, role);
}
