// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Backups.Application.Common;
using Pole.Features.Backups.Application.Mongo;
using Pole.Features.Backups.Domain;
using Pole.Features.Outbox.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;

namespace Pole.Features.Backups.Application.Destinations;

public sealed record BackupDestinationDeleted;

public sealed record BackupDestinationInUse;

public sealed record BackupDestinationCleanupPending;

internal union RemoveBackupDestinationOutcome(
    BackupDestinationDeleted,
    BackupDestinationInUse,
    BackupDestinationCleanupPending,
    BackupDestinationRegistrationConflict);

public sealed class BackupDestinationDeletion(
    IMongoCollection<BackupDestination> destinations,
    IMongoCollection<BackupArchive> archives,
    StoreOutboxWrites outbox,
    IResourceRegistrar registrar,
    GetResourceDeploymentFinalizationReadiness readiness,
    PurgeDeletedResourceDeployments purge
)
{
    /// <summary>
    ///     Removes a destination that the caller loaded in this session. No archive may refer to it, not even an old one:
    ///     the copies would lose the storage that restores them. The files in the bucket stay.
    /// </summary>
    internal async Task<RemoveBackupDestinationOutcome> RemoveAsync(
        BackupDestination current,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        if (await archives.Find(session, BackupDispatchFilters.DestinationArchives(current.TenantId, current.Id))
                .AnyAsync(ct))
            return new BackupDestinationInUse();

        var state = await readiness(new(current.TenantId, BackupResourceTypes.Destination, current.Id), session, ct);
        switch (state)
        {
            case ResourceDeploymentFinalizationReadiness.Waiting:
                return new BackupDestinationCleanupPending();
            case ResourceDeploymentFinalizationReadiness.Ready:
                if (await purge(
                        new(current.TenantId, BackupResourceTypes.Destination, current.Id),
                        session,
                        ct) is ResourceDeploymentFinalizationConflict)
                    return new BackupDestinationCleanupPending();
                break;
            case ResourceDeploymentFinalizationReadiness.Missing:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(state));
        }

        if (await registrar.UnregisterAsync(
                new(current.TenantId, current.ResourceGroupId, BackupResourceTypes.Destination, current.Id),
                session,
                ct) is not ResourceUnregistered)
            return new BackupDestinationRegistrationConflict();

        await destinations.DeleteOneAsync(
            session,
            BackupsFilters<BackupDestination>.ById(current.TenantId, current.Id),
            cancellationToken: ct);
        await outbox(session, [BackupConfigurationNotifications.DestinationRemoved(current)], ct);
        return new BackupDestinationDeleted();
    }
}
