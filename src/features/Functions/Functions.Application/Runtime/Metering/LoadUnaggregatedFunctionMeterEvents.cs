// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Functions.Application.Mongo;
using Pole.Features.Functions.Domain;

namespace Pole.Features.Functions.Application.Runtime.Metering;

/// <summary>A record to count. It holds no other field, so a record that cannot be read does not fail the sweep.</summary>
public sealed record DueFunctionMeterEvent(
    string Id,
    DateTime AggregationDueAtUtc
);

/// <summary>Loads the uncounted records that are due, the longest due first.</summary>
public delegate Task<IReadOnlyList<DueFunctionMeterEvent>> LoadUnaggregatedFunctionMeterEvents(
    int take,
    CancellationToken cancellationToken = default);

public sealed class MongoLoadUnaggregatedFunctionMeterEvents(
    IMongoCollection<FunctionMeterEvent> functionMeterEvents,
    TimeProvider timeProvider
)
{
    public async Task<IReadOnlyList<DueFunctionMeterEvent>> InvokeAsync(
        int take,
        CancellationToken cancellationToken = default) => await functionMeterEvents
        .Find(FunctionMeterAggregationFilters.UnaggregatedDueAt(timeProvider.GetUtcNow().UtcDateTime))
        .SortBy(meter => meter.AggregationDueAtUtc)
        .Limit(take)
        .Project(meter => new DueFunctionMeterEvent(meter.Id, meter.AggregationDueAtUtc))
        .ToListAsync(cancellationToken);
}
