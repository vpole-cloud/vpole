// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Backups.Application.Mongo;
using Pole.Features.Backups.Domain;
using Pole.Features.Core.Multitenancy;

namespace Pole.Features.Backups.Application.Operations;

/// <summary>
///     Finds the group of a backup operation the caller can see: its archive's group, stored when it was created. An
///     operation outside the read scope is reported with <see cref="NotFound" />, the feature's own 404.
/// </summary>
internal sealed class BackupOperationGroupLocator(
    IMongoCollection<BackupOperation> operations
) : IResourceGroupLocator<BackupOperation>
{
    public static ResourceNotFoundProblem NotFound { get; } = new(
        "backups.not-found",
        "Backup operation not found",
        "operationId");

    public Task<string?> LocateAsync(
        TenantReadScope scope,
        string resourceId,
        CancellationToken cancellationToken) => operations
        .Find(BackupOperationFilters.VisibleById(scope, resourceId))
        .Project(operation => (string?)operation.ResourceGroupId)
        .FirstOrDefaultAsync(cancellationToken);
}
