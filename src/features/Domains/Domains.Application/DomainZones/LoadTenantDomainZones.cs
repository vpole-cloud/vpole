// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Domains.Application.Common;
using Pole.Features.Domains.Application.Mongo;
using Pole.Features.Domains.Contracts;
using Pole.Features.Domains.Domain;

namespace Pole.Features.Domains.Application.DomainZones;

public delegate Task<IReadOnlyList<TenantDomainZoneSnapshot>> LoadTenantDomainZones(
    string tenantId,
    CancellationToken cancellationToken = default);

internal sealed class MongoLoadTenantDomainZones(
    IMongoCollection<TenantDomainZone> zones
)
{
    public async Task<IReadOnlyList<TenantDomainZoneSnapshot>> InvokeAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        var snapshots = await zones.Find(DomainFilters.ZoneForTenant(tenantId))
            .SortBy(zone => zone.Domain)
            .ThenBy(zone => zone.Id)
            .ToListAsync(cancellationToken);
        return snapshots.Select(DomainContractMappings.ToSnapshot).ToArray();
    }
}
