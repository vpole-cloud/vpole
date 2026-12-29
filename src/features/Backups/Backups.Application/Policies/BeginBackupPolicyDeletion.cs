// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Backups.Application.Mongo;
using Pole.Features.Backups.Domain;
using Pole.Features.Events.Abstractions;
using Pole.Features.Outbox.Contracts;

namespace Pole.Features.Backups.Application.Policies;

public sealed class BeginBackupPolicyDeletion(
    IMongoCollection<BackupPolicy> policies,
    StoreOutboxWrites outbox,
    TimeProvider clock
)
{
    /// <summary>
    ///     Starts stopping a policy that the caller loaded in this session. Its archive and copies stay. Returns the
    ///     stopping policy, or <see langword="null" /> when an earlier request already stops it.
    /// </summary>
    internal async Task<BackupPolicy?> StopAsync(
        BackupPolicy current,
        IClientSessionHandle session,
        CancellationToken ct)
    {
        if (current.Deleting)
            return null;

        var eventCore = EventCore.Create(current.TenantId);
        var retiring = current.BeginStopping(
            new BackupExecutionOrigin(eventCore.TraceId, eventCore.CorrelationId),
            clock.GetUtcNow().UtcDateTime);
        await policies.ReplaceOneAsync(
            session,
            BackupsFilters<BackupPolicy>.ById(current.TenantId, current.Id),
            retiring,
            cancellationToken: ct);
        await outbox(session, BackupPolicyNotifications.Changed(retiring), ct);
        return retiring;
    }
}
