// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.PrivateAccess.Application.Mongo;
using Pole.Features.PrivateAccess.Domain;

namespace Pole.Features.PrivateAccess.Application.Grants;

/// <summary>The subject's active grants in <paramref name="scope" />, the tenant and groups the caller may read.</summary>
public delegate Task<IReadOnlyList<PrivateAccessGrant>> LoadOwnPrivateAccessGrants(
    TenantReadScope scope,
    string subjectUserId,
    DateTime nowUtc,
    CancellationToken cancellationToken = default);

/// <summary>The subject's active grants for one resource, empty when the resource lies outside <paramref name="scope" />.</summary>
public delegate Task<IReadOnlyList<PrivateAccessGrant>> LoadOwnPrivateAccessResourceGrants(
    TenantReadScope scope,
    string subjectUserId,
    string resourceType,
    string resourceId,
    DateTime nowUtc,
    CancellationToken cancellationToken = default);

public delegate Task<IReadOnlyList<PrivateAccessGrant>> LoadTenantPrivateAccessGrants(
    string tenantId,
    CancellationToken cancellationToken = default);

public delegate Task<PrivateAccessGrant?> LoadPrivateAccessGrant(
    string tenantId,
    string grantId,
    CancellationToken cancellationToken = default);

internal sealed class MongoLoadOwnPrivateAccessGrants(
    IMongoCollection<PrivateAccessGrant> grants
)
{
    public async Task<IReadOnlyList<PrivateAccessGrant>> InvokeAsync(
        TenantReadScope scope,
        string subjectUserId,
        DateTime nowUtc,
        CancellationToken cancellationToken = default)
    {
        var filter = PrivateAccessFilters.OwnActiveGrants(scope, subjectUserId, nowUtc);
        return await grants.Find(filter).SortByDescending(item => item.CreatedAtUtc).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PrivateAccessGrant>> LoadResourceAsync(
        TenantReadScope scope,
        string subjectUserId,
        string resourceType,
        string resourceId,
        DateTime nowUtc,
        CancellationToken cancellationToken = default)
    {
        var filter = PrivateAccessFilters.OwnActiveResourceGrants(
            scope,
            subjectUserId,
            resourceType,
            resourceId,
            nowUtc);
        return await grants.Find(filter).SortByDescending(item => item.CreatedAtUtc).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PrivateAccessGrant>> LoadTenantAsync(
        string tenantId,
        CancellationToken cancellationToken = default) => await grants
        .Find(PrivateAccessFilters.GrantsForTenant(tenantId))
        .SortByDescending(item => item.CreatedAtUtc)
        .ToListAsync(cancellationToken);

    public Task<PrivateAccessGrant?> LoadOneAsync(
        string tenantId,
        string grantId,
        CancellationToken cancellationToken = default) => grants.Find(PrivateAccessFilters.Grant(tenantId, grantId))
        .FirstOrDefaultAsync(cancellationToken)!;
}
