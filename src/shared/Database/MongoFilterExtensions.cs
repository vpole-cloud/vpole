// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Linq.Expressions;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Multitenancy.Primitives;

namespace Pole.Database;

public static class MongoFilterExtensions
{
    public static FilterDefinition<TDocument> ForTenant<TDocument>(
        this FilterDefinitionBuilder<TDocument> builder,
        TenantContext tenantContext)
        where TDocument : ITenantOwned
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(tenantContext);

        return builder.Eq(document => document.TenantId, tenantContext.TenantId);
    }

    public static FilterDefinition<TDocument> ForTenant<TDocument>(
        this FilterDefinitionBuilder<TDocument> builder,
        string tenantId)
        where TDocument : ITenantOwned
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        return builder.Eq(document => document.TenantId, tenantId);
    }

    /// <summary>
    ///     The tenant and resource-group condition of a user-facing read. Use it for every group-owned document;
    ///     an empty selection matches nothing.
    /// </summary>
    public static FilterDefinition<TDocument> ForReadScope<TDocument>(
        this FilterDefinitionBuilder<TDocument> builder,
        TenantReadScope scope)
        where TDocument : IResourceGroupOwned => builder.InReadScope(document => document.ResourceGroupId, scope);

    /// <summary>
    ///     The read-scope decision for a tenant-owned document whose group is another field, such as a
    ///     <c>ResourceGroup</c> identified by its own ID. Prefer <see cref="ForReadScope{TDocument}" />.
    /// </summary>
    public static FilterDefinition<TDocument> InReadScope<TDocument>(
        this FilterDefinitionBuilder<TDocument> builder,
        Expression<Func<TDocument, string>> resourceGroupField,
        TenantReadScope scope)
        where TDocument : ITenantOwned
    {
        ArgumentNullException.ThrowIfNull(resourceGroupField);

        return builder.InReadScope(scope, resourceGroupField);
    }

    /// <summary>
    ///     The one implementation of the read-scope decision. A document that belongs to several groups at once, such
    ///     as a connection between resources of two groups, names each group field: it matches only when every one of
    ///     <paramref name="resourceGroupFields" /> lies in the scope, so its lists, totals and locators hide it when any
    ///     of its groups is hidden.
    /// </summary>
    public static FilterDefinition<TDocument> InReadScope<TDocument>(
        this FilterDefinitionBuilder<TDocument> builder,
        TenantReadScope scope,
        params Expression<Func<TDocument, string>>[] resourceGroupFields)
        where TDocument : ITenantOwned
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(resourceGroupFields);
        if (resourceGroupFields.Length == 0 || resourceGroupFields.Any(field => field is null))
            throw new ArgumentException(
                "At least one resource group field is required, and none may be null.",
                nameof(resourceGroupFields));

        var tenant = builder.ForTenant(scope.TenantId);
        return scope.Groups is AllResourceGroups
            ? tenant
            : builder.And(
                resourceGroupFields.Select(field => builder.InResourceGroups(field, scope.Groups)).Prepend(tenant));
    }

    /// <summary>
    ///     Only the group part of the read-scope decision, for a group recorded inside a document that the tenant
    ///     condition already selected, such as an audit record's subject. Every group matches everything, including a
    ///     missing group; selected groups match only themselves.
    /// </summary>
    public static FilterDefinition<TDocument> InResourceGroups<TDocument>(
        this FilterDefinitionBuilder<TDocument> builder,
        Expression<Func<TDocument, string>> resourceGroupField,
        ResourceGroupSelection groups)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(resourceGroupField);

        return groups switch
        {
            AllResourceGroups => builder.Empty,
            SelectedResourceGroups selected => builder.In(resourceGroupField, selected.Ids),
        };
    }
}
