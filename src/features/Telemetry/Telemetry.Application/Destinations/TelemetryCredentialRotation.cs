// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Outbox.Contracts;
using Pole.Features.Telemetry.Application.Mongo;
using Pole.Features.Telemetry.Domain;
using Pole.Features.Telemetry.Events;

namespace Pole.Features.Telemetry.Application.Destinations;

/// <summary>Tells the readers of a destination that a Secret it references has new values.</summary>
public sealed class TelemetryCredentialRotation(
    IMongoCollection<TelemetryDestination> destinations,
    MongoRunTransaction transactions,
    StoreOutboxWrites outbox
)
{
    public Task ReportAsync(string tenantId, string resourceGroupId, string secretId, CancellationToken ct) =>
        transactions.InvokeOutcomeAsync<bool>(
            async (transaction, token) =>
            {
                var affected = await destinations.Find(
                        transaction.Session,
                        TelemetryDestinationFilters.UsingSecret(tenantId, resourceGroupId, secretId))
                    .ToListAsync(token);
                if (affected.Count > 0)
                    await outbox(
                        transaction.Session,
                        [
                            .. affected.Select(destination => TelemetryDestinationNotifications.Changed(
                                destination,
                                TelemetryDestinationChange.CredentialsRotated)),
                        ],
                        token);
                return transaction.Commit(affected.Count > 0);
            },
            ct);
}
