// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Domains.Application.Common;
using Pole.Features.Domains.Application.Mongo;
using Pole.Features.Domains.Contracts;
using Pole.Features.Domains.Domain;

namespace Pole.Features.Domains.Application.HostnameBindings;

/// <summary>How many hostnames of the tenant each zone has. A zone without any is not in the answer.</summary>
public delegate Task<IReadOnlyDictionary<string, long>> CountDomainZoneBindings(
    string tenantId,
    IReadOnlyCollection<string> zoneIds,
    CancellationToken cancellationToken = default);

internal sealed class MongoCountDomainZoneBindings(
    IMongoCollection<HostnameBinding> bindings
)
{
    public async Task<IReadOnlyDictionary<string, long>> InvokeAsync(
        string tenantId,
        IReadOnlyCollection<string> zoneIds,
        CancellationToken cancellationToken = default)
    {
        var counts = await bindings.Aggregate()
            .Match(DomainFilters.BindingsForTenantZones(tenantId, zoneIds))
            .Group(
                binding => binding.TenantDomainZoneId,
                group => new { ZoneId = group.Key, Count = group.LongCount() })
            .ToListAsync(cancellationToken);
        return counts.ToDictionary(item => item.ZoneId, item => item.Count);
    }
}
