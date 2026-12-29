// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Telemetry.Application.Common;
using Pole.Features.Telemetry.Application.Destinations;
using Pole.Features.Telemetry.Application.Mongo;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.Telemetry.Domain;

namespace Pole.Features.Telemetry.Application.Exporter;

/// <summary>What the last checks have found, for the API.</summary>
public sealed class TelemetryDeliveryReads(
    IMongoCollection<TelemetryDeliveryCheckpoint> checkpoints,
    IMongoCollection<TelemetryDestinationDelivery> deliveries,
    IMongoCollection<TelemetrySenderWithoutHeader> senders,
    TimeProvider time
)
{
    /// <summary>The state of each destination with all signals that somebody has chosen for it.</summary>
    public async Task<IReadOnlyDictionary<string, TelemetryDeliveryStateDto>> LoadAsync(
        string tenantId,
        IReadOnlyCollection<string> destinationIds,
        ILookup<string, TelemetryDestinationUser> users,
        CancellationToken ct)
    {
        if (destinationIds.Count == 0)
            return new Dictionary<string, TelemetryDeliveryStateDto>();
        var stored = (await deliveries.Find(TelemetryDeliveryFilters.Deliveries(tenantId, destinationIds))
            .ToListAsync(ct)).ToDictionary(delivery => delivery.Id, StringComparer.Ordinal);
        var exporter = await LoadExporterAsync(ct);
        return destinationIds.Distinct(StringComparer.Ordinal)
            .ToDictionary(
                id => id,
                id => TelemetryDeliveryStateDto.From(
                    new TelemetrySignals(
                        users[id].Any(user => user.Signals.Logs),
                        users[id].Any(user => user.Signals.Metrics),
                        users[id].Any(user => user.Signals.Traces)),
                    stored.GetValueOrDefault(id),
                    exporter),
                StringComparer.Ordinal);
    }

    /// <summary>
    ///     The state of these signals only, such as those that one service sends. Its data shares a queue with that of
    ///     others.
    /// </summary>
    public async Task<TelemetryDeliveryStateDto> LoadAsync(
        string tenantId,
        string destinationId,
        TelemetrySignals signals,
        CancellationToken ct) => TelemetryDeliveryStateDto.From(
        signals,
        await deliveries.Find(TelemetryDeliveryFilters.Delivery(tenantId, destinationId)).FirstOrDefaultAsync(ct),
        await LoadExporterAsync(ct));

    /// <summary>OTLP that the service sent without the header of vPole. Null when nothing was dropped lately.</summary>
    public async Task<TelemetryDropCounts?> LoadDroppedAsync(
        string tenantId,
        string resourceId,
        CancellationToken ct) => Counts(
        (await senders.Find(TelemetryDeliveryFilters.Sender(tenantId, resourceId)).FirstOrDefaultAsync(ct))?.Dropped);

    /// <summary>OTLP with the header of another pod, of all tenants together.</summary>
    public async Task<TelemetryDropCounts?> LoadDroppedWithOtherHeaderAsync(CancellationToken ct) => Counts(
        (await checkpoints.Find(TelemetryDeliveryFilters.Checkpoint()).FirstOrDefaultAsync(ct))?.OtherHeader);

    private async Task<TelemetryDeliveryCheckpoint> LoadExporterAsync(CancellationToken ct) =>
        await checkpoints.Find(TelemetryDeliveryFilters.Checkpoint()).FirstOrDefaultAsync(ct) ??
        TelemetryDeliveryCheckpoint.Initial;

    private TelemetryDropCounts? Counts(DroppedSignals? dropped)
    {
        return dropped?.At(time.GetUtcNow().UtcDateTime) is { HasAny: true } current
            ? new TelemetryDropCounts(Signal(current.Logs), Signal(current.Metrics), Signal(current.Traces))
            : null;

        static TelemetryDropCount? Signal(DroppedSignal? signal) => signal is null
            ? null
            : new TelemetryDropCount(signal.Count, signal.SinceUtc, signal.LastAtUtc);
    }
}
