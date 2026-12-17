// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Backups.Application.Mongo;
using Pole.Features.Backups.Domain;
using Pole.Features.Core.Multitenancy;

namespace Pole.Features.Backups.Application.Archives;

/// <summary>
///     Finds the group of a backup archive the caller can see: its source's group, stored in its placement. A retired
///     archive keeps it after its policy and source are gone. An archive outside the read scope is reported with
///     <see cref="NotFound" />, the feature's own 404.
/// </summary>
internal sealed class BackupArchiveGroupLocator(
    IMongoCollection<BackupArchive> archives
) : IResourceGroupLocator<BackupArchive>
{
    public static ResourceNotFoundProblem NotFound { get; } = new(
        "backups.not-found",
        "Backup archive not found",
        "archiveId");

    public Task<string?> LocateAsync(
        TenantReadScope scope,
        string resourceId,
        CancellationToken cancellationToken) => archives
        .Find(BackupArchiveFilters.VisibleById(scope, resourceId))
        .Project(archive => (string?)archive.Placement.ResourceGroupId)
        .FirstOrDefaultAsync(cancellationToken);
}
