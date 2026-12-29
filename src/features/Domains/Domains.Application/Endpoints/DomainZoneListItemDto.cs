// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Domains.Contracts;
using Pole.Features.GitOps.Contracts;

namespace Pole.Features.Domains.Application.Endpoints;

/// <summary>A zone in the list, with the number of hostnames that its own page lists.</summary>
public sealed record DomainZoneListItemDto(
    string Id,
    string TenantId,
    string Label,
    string Domain,
    string Kind,
    long Revision,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    string? TechnicalName,
    GitResourceStatus? GitOps,
    long AddressCount
)
{
    public static DomainZoneListItemDto FromSnapshot(
        TenantDomainZoneSnapshot snapshot,
        GitResourceStatus? ownership,
        long addressCount) => new(
        snapshot.Id,
        snapshot.TenantId,
        snapshot.Label,
        snapshot.Domain,
        snapshot.Kind,
        snapshot.Revision,
        snapshot.CreatedAtUtc,
        snapshot.UpdatedAtUtc,
        snapshot.TechnicalName,
        ownership,
        addressCount);
}
