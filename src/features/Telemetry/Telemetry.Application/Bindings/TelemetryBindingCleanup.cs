// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Outbox.Contracts;
using Pole.Features.Telemetry.Application.Mongo;
using Pole.Features.Telemetry.Domain;

namespace Pole.Features.Telemetry.Application.Bindings;

/// <summary>
///     Removes what a deleted resource or group left behind. Repeated deliveries find nothing and publish nothing.
/// </summary>
public sealed class TelemetryBindingCleanup(
    IMongoCollection<TelemetryBinding> bindings,
    IMongoCollection<TelemetryGroupDefault> groupDefaults,
    MongoRunTransaction transactions,
    StoreOutboxWrites outbox
)
{
    public Task RemoveForResourceAsync(
        string tenantId,
        string resourceType,
        string resourceId,
        CancellationToken ct) => transactions.InvokeOutcomeAsync<bool>(
        async (transaction, token) =>
        {
            var removed = await bindings.FindOneAndDeleteAsync(
                transaction.Session,
                TelemetryBindingFilters.ForResource(tenantId, resourceType, resourceId),
                cancellationToken: token);
            if (removed is not null)
                await outbox(transaction.Session, [EffectiveTelemetryNotifications.Changed(removed)], token);
            return transaction.Commit(removed is not null);
        },
        ct);

    public Task RemoveForGroupAsync(string tenantId, string resourceGroupId, CancellationToken ct) =>
        transactions.InvokeOutcomeAsync<bool>(
            async (transaction, token) =>
            {
                var removed = await groupDefaults.FindOneAndDeleteAsync(
                    transaction.Session,
                    TelemetryGroupDefaultFilters.ForGroup(tenantId, resourceGroupId),
                    cancellationToken: token);
                if (removed is not null)
                    await outbox(transaction.Session, [EffectiveTelemetryNotifications.Changed(removed)], token);
                return transaction.Commit(removed is not null);
            },
            ct);
}
