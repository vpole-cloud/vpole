// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Xunit;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>
///     Every Mediator request of the production features declares exactly one access classification, including
///     requests that a handler constructs itself and the endpoint convention therefore cannot see.
/// </summary>
public sealed class OperationAccessArchitectureTests
{
    private static readonly TenantPermissionCatalog Catalog = new(ProductionFeatures.PermissionSets);

    [Fact]
    public void Every_production_request_declares_its_access()
    {
        Assert.NotEmpty(ProductionFeatures.MediatorRequests);
        var errors = ProductionFeatures.MediatorRequests
            .Select(type => OperationAccess.Validate(type, Catalog))
            .OfType<string>()
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors));
    }

    [Fact]
    public void The_transitional_read_and_write_markers_are_gone()
    {
        Assert.Null(typeof(ITenantOperation).Assembly.GetType("Pole.Features.Core.Multitenancy.ITenantReadOperation"));
        Assert.Null(typeof(ITenantOperation).Assembly.GetType("Pole.Features.Core.Multitenancy.ITenantWriteOperation"));
        Assert.Null(typeof(ITenantOperation).Assembly.GetType("Pole.Features.Core.Multitenancy.ITenantCreateOperation"));
    }

    [Fact]
    public void Every_feature_set_uses_its_own_namespace_once()
    {
        Assert.Equal(
            ProductionFeatures.PermissionSets.Count,
            ProductionFeatures.PermissionSets.Select(set => set.Namespace).Distinct(StringComparer.Ordinal).Count());
    }

    /// <summary>The agreed target matrix of issue #133 for sensitive actions.</summary>
    [Theory]
    [InlineData("pole/postgres.credentials.read", TenantRole.Admin)]
    [InlineData("pole/postgres.credentials.rotate", TenantRole.Admin)]
    [InlineData("pole/seaweedfs.credentials.read", TenantRole.Admin)]
    [InlineData("pole/seaweedfs.credentials.rotate", TenantRole.Admin)]
    [InlineData("pole/secrets.managed-bindings.write", TenantRole.Admin)]
    [InlineData("pole/web-services.deployment-tokens.manage", TenantRole.Admin)]
    [InlineData("pole/gitops.manage", TenantRole.Admin)]
    [InlineData("pole/git-providers.manage", TenantRole.Admin)]
    [InlineData("pole/backups.restore", TenantRole.Admin)]
    [InlineData("pole/backups.archives.forget", TenantRole.Admin)]
    [InlineData("pole/private-access.grants.manage", TenantRole.Admin)]
    [InlineData("pole/audit.tenant.read", TenantRole.Admin)]
    [InlineData("pole/tenants.members.manage", TenantRole.Admin)]
    [InlineData("pole/tenants.owners.manage", TenantRole.Owner)]
    [InlineData("pole/web-services.write", TenantRole.Member)]
    [InlineData("pole/web-services.delete", TenantRole.Member)]
    [InlineData("pole/web-services.read", TenantRole.Viewer)]
    public void Sensitive_permissions_belong_to_their_target_roles(string permission, TenantRole minimum)
    {
        Assert.True(Catalog.Contains(permission), $"'{permission}' is not declared.");
        foreach (var role in Enum.GetValues<TenantRole>())
            Assert.Equal(role >= minimum, Catalog.Grants(role, permission));
    }
}
