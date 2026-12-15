// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Backups.Application.Configuration;
using Pole.Features.Backups.Application.Mongo;
using Pole.Features.Backups.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;

namespace Pole.Features.Backups.Application.Destinations;

public sealed class BackupDestinationQueries(
    IMongoCollection<BackupDestination> destinations,
    IGitOpsMutations git
)
{
    public async Task<BackupDestinationDto?> DestinationAsync(
        string tenant,
        string id,
        CancellationToken ct)
    {
        var row = await destinations.Find(BackupsFilters<BackupDestination>.ById(tenant, id)).SingleOrDefaultAsync(ct);
        if (row is null)
            return null;
        return BackupDestinationDto.From(row) with
        {
            GitOps = await git.StatusAsync(new(tenant, BackupDeclarationKinds.Destination, id), ct)
        };
    }

    /// <summary>The destinations in <paramref name="scope" />, the tenant and groups the caller may list.</summary>
    public async Task<BackupDestinationDto[]> DestinationsAsync(TenantReadScope scope, CancellationToken ct)
    {
        var tenant = scope.TenantId;
        var rows = await destinations.Find(BackupDestinationFilters.ForList(scope))
            .SortBy(d => d.Name)
            .ToListAsync(ct);
        var ownership = await git.StatusesAsync(
            new(tenant, BackupDeclarationKinds.Destination, rows.Select(d => d.Id).ToArray()),
            ct);
        return rows.Select(d => BackupDestinationDto.From(d) with { GitOps = ownership.GetValueOrDefault(d.Id) })
            .ToArray();
    }
}
