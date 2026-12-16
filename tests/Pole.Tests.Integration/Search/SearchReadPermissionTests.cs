// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.Search.Application;
using Pole.Features.Search.Application.Common;
using Pole.Features.Search.Contracts;
using Pole.Tests.Integration.Infrastructure;
using Pole.Workloads;
using Xunit;

namespace Pole.Tests.Integration.Search;

/// <summary>
///     Which read permission scopes each searchable type. A type the production composition registers must appear in
///     this table, so a new provider cannot become searchable without a reviewed read permission.
/// </summary>
public sealed class SearchReadPermissionTests
{
    /// <summary>Every searchable type and the owning feature's resource-group read permission.</summary>
    private static readonly IReadOnlyDictionary<string, string> ReadPermissionByType = new Dictionary<string, string>
    {
        ["pole/resource-group"] = "pole/resource-groups.read",
        ["pole/web-service"] = "pole/web-services.read",
        ["pole/redis"] = "pole/redis.read",
        ["pole/postgresql"] = "pole/postgres.read",
        ["pole/seaweedfs"] = "pole/seaweedfs.read",
    };

    private static readonly TenantPermissionCatalog Catalog = new(ProductionFeatures.PermissionSets);

    private static IReadOnlyList<SearchSourceType> ProductionTypes { get; } = ProductionFeatures.ProductionRegistrations
        .Where(descriptor => descriptor.ServiceType == typeof(SearchSourceType))
        .Select(descriptor => descriptor.ImplementationInstance)
        .OfType<SearchSourceType>()
        .ToArray();

    [Fact]
    public void Every_production_search_type_reads_with_its_owning_feature_permission()
    {
        Assert.Equal(
            ReadPermissionByType.OrderBy(pair => pair.Key, StringComparer.Ordinal),
            ProductionTypes.Select(type => KeyValuePair.Create(type.ResourceTypeId.Value, type.ReadPermission))
                .OrderBy(pair => pair.Key, StringComparer.Ordinal));
    }

    [Fact]
    public void Every_read_permission_is_declared_with_the_resource_group_scope()
    {
        foreach (var permission in ReadPermissionByType.Values)
            Assert.Equal(TenantPermissionScope.ResourceGroup, Catalog.ScopeOf(permission));

        _ = new SearchSourceTypeRegistry(ProductionTypes, Catalog);
    }

    /// <summary>Search itself is a tenant permission: the per-type scopes, not the operation, decide what is visible.</summary>
    [Fact]
    public void The_search_operation_is_a_tenant_operation_without_a_resource_group_target()
    {
        Assert.Equal(TenantPermissionScope.Tenant, Catalog.ScopeOf(SearchPermissions.Read));
        Assert.Equal([OperationAccessKind.Tenant], OperationAccess.Of(typeof(GetSearchRequest)));
        Assert.Empty(ResourceGroupDeclarations.Of(typeof(GetSearchRequest)));
        Assert.False(OperationAccess.IsResourceGroupTargetPending(typeof(GetSearchRequest)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("pole/undeclared.read")]
    [InlineData(SearchPermissions.Read)]
    public void A_type_without_a_declared_resource_group_read_permission_is_rejected_at_startup(string permission)
    {
        var type = new SearchSourceType(ResourceTypeId.Create("third-party/gadget"), "Gadget", 9, permission);

        var error = Assert.Throws<ArgumentException>(() => new SearchSourceTypeRegistry([type], Catalog));

        Assert.Contains("third-party/gadget", error.Message);
    }
}
