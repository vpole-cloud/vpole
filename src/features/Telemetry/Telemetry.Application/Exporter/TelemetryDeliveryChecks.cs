// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Telemetry.Application.Mongo;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.Telemetry.Domain;

namespace Pole.Features.Telemetry.Application.Exporter;

/// <summary>Gives each check of the deliveries to one server and keeps what it has seen.</summary>
public sealed class TelemetryDeliveryChecks(
    IMongoCollection<TelemetryDeliveryCheckpoint> checkpoints,
    IMongoCollection<TelemetryDestinationDelivery> deliveries,
    IMongoCollection<TelemetrySenderWithoutHeader> senders,
    IMongoCollection<TelemetryDestination> destinations,
    MongoRunTransaction transactions,
    TimeProvider time
)
{
    /// <summary>A tenant with many senders must not fill the database, or hide those of others.</summary>
    internal const int MaximumSendersOfTenant = 100;

    // The lease is longer, so that a server that is only slow cannot meet the next one.
    private static readonly TimeSpan LongestCheck = TimeSpan.FromMinutes(2);

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>The <see cref="RunTelemetryDeliveryCheck" /> contract.</summary>
    public async Task<bool> RunAsync(
        Func<TelemetryDeliveryCheck, CancellationToken, Task<TelemetryExporterObservation?>> work,
        CancellationToken ct)
    {
        var stored = await checkpoints.Find(TelemetryDeliveryFilters.Checkpoint()).FirstOrDefaultAsync(ct);
        var current = stored ?? TelemetryDeliveryCheckpoint.Initial;
        if (!current.IsDue(Now))
            return false;
        var claimed = current.Claim(Now);
        if (!await TryClaimAsync(stored, claimed, ct))
            return false;

        var saved = false;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(LongestCheck);
            var observation = await work(
                new TelemetryDeliveryCheck(
                    claimed.Positions.ToImmutableDictionary(
                        position => position.PodUid,
                        position => position.AtUtc,
                        StringComparer.Ordinal)),
                limit.Token);
            switch (observation)
            {
                case TelemetryDeliveryObservation seen:
                    await SaveAsync(claimed, seen, ct);
                    saved = true;
                    break;
                case TelemetryExporterStopped:
                    await checkpoints.ReplaceOneAsync(
                        TelemetryDeliveryFilters.AtRevision(claimed),
                        claimed.Stop(Now),
                        cancellationToken: ct);
                    saved = true;
                    break;
            }
        }
        finally
        {
            // Also when the server stops: another one can then continue.
            if (!saved)
                await checkpoints.ReplaceOneAsync(
                    TelemetryDeliveryFilters.AtRevision(claimed),
                    claimed.Release(),
                    cancellationToken: CancellationToken.None);
        }

        return true;
    }

    private async Task<bool> TryClaimAsync(
        TelemetryDeliveryCheckpoint? stored,
        TelemetryDeliveryCheckpoint claimed,
        CancellationToken ct)
    {
        if (stored is not null)
            return (await checkpoints.ReplaceOneAsync(
                TelemetryDeliveryFilters.AtRevision(stored),
                claimed,
                cancellationToken: ct)).MatchedCount == 1;
        try
        {
            await checkpoints.InsertOneAsync(claimed, cancellationToken: ct);
            return true;
        }
        catch (MongoWriteException exception) when (MongoDuplicateKey.IsForIdIndex(
                                                        exception,
                                                        TelemetryCollections.DeliveryCheckpoints))
        {
            return false;
        }
    }

    /// <summary>In one transaction, because the positions say that everything before them is already counted.</summary>
    private Task<bool> SaveAsync(
        TelemetryDeliveryCheckpoint claimed,
        TelemetryDeliveryObservation observation,
        CancellationToken ct) => transactions.InvokeOutcomeAsync<bool>(
        async (transaction, token) =>
        {
            var now = Now;
            var session = transaction.Session;
            var completed = claimed.Complete(
                [
                    .. observation.ReadUntil
                        .OrderBy(position => position.Key, StringComparer.Ordinal)
                        .Select(position => new TelemetryLogPosition(position.Key, position.Value)),
                ],
                Add(claimed.OtherHeader, observation.Dropped.Where(drop => drop.Sender is null)).At(now),
                now);
            var written = await checkpoints.ReplaceOneAsync(
                session,
                TelemetryDeliveryFilters.AtRevision(claimed),
                completed,
                cancellationToken: token);
            // The lease has ended, and another server reads the same lines.
            if (written.MatchedCount != 1)
                return transaction.Abort(false);
            await SaveDeliveriesAsync(session, observation, now, token);
            await SaveSendersAsync(session, observation, now, token);
            return transaction.Commit(true);
        },
        ct);

    private async Task SaveDeliveriesAsync(
        IClientSessionHandle session,
        TelemetryDeliveryObservation observation,
        DateTime now,
        CancellationToken ct)
    {
        var known = (await deliveries.Find(session, TelemetryDeliveryFilters.DeliveriesOfAllTenants()).ToListAsync(ct))
            .ToDictionary(delivery => delivery.Id, StringComparer.Ordinal);
        // The exporter does not know tenants, and a destination can be deleted while it still runs there.
        var existing = await destinations
            .Find(session, TelemetryDestinationFilters.OfAllTenants(observation.Destinations.Keys))
            .Project(destination => new { destination.Id, destination.TenantId })
            .ToListAsync(ct);
        var changes = new List<WriteModel<TelemetryDestinationDelivery>>();
        foreach (var destination in existing)
        {
            var before = known.GetValueOrDefault(destination.Id);
            var after = Observe(
                before ?? TelemetryDestinationDelivery.Create(destination.Id, destination.TenantId),
                observation.Destinations[destination.Id],
                now);
            if (after != before)
                changes.Add(
                    new ReplaceOneModel<TelemetryDestinationDelivery>(
                        TelemetryDeliveryFilters.Delivery(destination.TenantId, destination.Id),
                        after) { IsUpsert = true });
        }

        // Nobody sends there any more. A later use begins without a state.
        changes.AddRange(
            known.Values
                .ExceptBy(existing.Select(destination => destination.Id), delivery => delivery.Id)
                .Select(delivery => new DeleteOneModel<TelemetryDestinationDelivery>(
                    TelemetryDeliveryFilters.Delivery(delivery.TenantId, delivery.Id))));
        if (changes.Count > 0)
            await deliveries.BulkWriteAsync(session, changes, cancellationToken: ct);
    }

    private async Task SaveSendersAsync(
        IClientSessionHandle session,
        TelemetryDeliveryObservation observation,
        DateTime now,
        CancellationToken ct)
    {
        var known = (await senders.Find(session, TelemetryDeliveryFilters.SendersOfAllTenants()).ToListAsync(ct))
            .ToDictionary(sender => (sender.TenantId, sender.Id));
        var changes = new List<WriteModel<TelemetrySenderWithoutHeader>>();
        var counts = known.Keys
            .CountBy(sender => sender.TenantId, StringComparer.Ordinal)
            .ToDictionary(StringComparer.Ordinal);
        var added = observation.Dropped
            .Where(drop => drop.Sender is not null)
            .ToLookup(drop => (drop.Sender!.TenantId, Id: drop.Sender.ResourceId));
        foreach (var key in known.Keys.Union(added.Select(sender => sender.Key)))
        {
            var before = known.GetValueOrDefault(key);
            var dropped = Add(before?.Dropped ?? DroppedSignals.None, added[key]).At(now);
            if (dropped == before?.Dropped)
                continue;
            var filter = TelemetryDeliveryFilters.Sender(key.TenantId, key.Id);
            if (!dropped.HasAny)
            {
                if (before is not null)
                    changes.Add(new DeleteOneModel<TelemetrySenderWithoutHeader>(filter));
            }
            else if (before is not null || Admit(key.TenantId))
                changes.Add(
                    new ReplaceOneModel<TelemetrySenderWithoutHeader>(
                        filter,
                        new TelemetrySenderWithoutHeader(key.Id, key.TenantId, dropped)) { IsUpsert = true });
        }

        if (changes.Count > 0)
            await senders.BulkWriteAsync(session, changes, cancellationToken: ct);
        return;

        bool Admit(string tenantId)
        {
            var count = counts.GetValueOrDefault(tenantId);
            counts[tenantId] = count + 1;
            return count < MaximumSendersOfTenant;
        }
    }

    private static TelemetryDestinationDelivery Observe(
        TelemetryDestinationDelivery delivery,
        TelemetryDestinationObservation observation,
        DateTime now) => observation switch
    {
        RunningTelemetryDestination running => delivery.Observe(
            running.Settings,
            ToDomain(running.Logs),
            ToDomain(running.Metrics),
            ToDomain(running.Traces),
            now),
        StoppedTelemetryDestination stopped => delivery.Stop(ToDomain(stopped.Failure), now),
    };

    private static SignalDeliveryObservation? ToDomain(TelemetrySignalObservation? signal) => signal is null
        ? null
        : new SignalDeliveryObservation(
            signal.Delivered,
            signal.Lost,
            signal.Retried,
            signal.Failure is { } failure ? ToDomain(failure) : null);

    internal static TelemetryDeliveryReason ToDomain(TelemetryDeliveryFailure failure) => failure switch
    {
        TelemetryDeliveryFailure.CredentialsRejected => TelemetryDeliveryReason.CredentialsRejected,
        TelemetryDeliveryFailure.NoAnswer => TelemetryDeliveryReason.NoAnswer,
        TelemetryDeliveryFailure.CertificateNotTrusted => TelemetryDeliveryReason.CertificateNotTrusted,
        TelemetryDeliveryFailure.AddressNotAllowed => TelemetryDeliveryReason.AddressNotAllowed,
        TelemetryDeliveryFailure.SecretNotReadable => TelemetryDeliveryReason.SecretNotReadable,
        TelemetryDeliveryFailure.RateLimited => TelemetryDeliveryReason.RateLimited,
        TelemetryDeliveryFailure.DestinationError => TelemetryDeliveryReason.DestinationError,
        TelemetryDeliveryFailure.RequestRefused => TelemetryDeliveryReason.RequestRefused,
        TelemetryDeliveryFailure.SettingsUnusable => TelemetryDeliveryReason.SettingsUnusable,
        TelemetryDeliveryFailure.CollectorUnavailable => TelemetryDeliveryReason.CollectorUnavailable,
        _ => TelemetryDeliveryReason.Unknown,
    };

    private static DroppedSignals Add(DroppedSignals current, IEnumerable<DroppedTelemetry> drops) => drops.Aggregate(
        current,
        (signals, drop) => drop.Signal switch
        {
            TelemetrySignalKind.Logs => signals with
            {
                Logs = DroppedSignal.Add(signals.Logs, drop.Count, drop.AtUtc),
            },
            TelemetrySignalKind.Metrics => signals with
            {
                Metrics = DroppedSignal.Add(signals.Metrics, drop.Count, drop.AtUtc),
            },
            TelemetrySignalKind.Traces => signals with
            {
                Traces = DroppedSignal.Add(signals.Traces, drop.Count, drop.AtUtc),
            },
            _ => signals,
        });
}
