// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Functions.Application.Mongo;
using Pole.Features.Functions.Domain;

namespace Pole.Features.Functions.Application.Runtime.Metering;

/// <summary>
///     Puts a record that could not be counted behind the others. Returns false when another server has counted or
///     postponed it meanwhile.
/// </summary>
public delegate Task<bool> PostponeFunctionMeterEvent(
    DueFunctionMeterEvent meter,
    CancellationToken cancellationToken = default);

public sealed class MongoPostponeFunctionMeterEvent(
    IMongoCollection<FunctionMeterEvent> functionMeterEvents,
    TimeProvider timeProvider
)
{
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(10);

    public async Task<bool> InvokeAsync(DueFunctionMeterEvent meter, CancellationToken cancellationToken = default)
    {
        var postponed = await functionMeterEvents.UpdateOneAsync(
            FunctionMeterAggregationFilters.StillDue(meter),
            Builders<FunctionMeterEvent>.Update.Set(
                candidate => candidate.AggregationDueAtUtc,
                timeProvider.GetUtcNow().Add(RetryDelay).UtcDateTime),
            cancellationToken: cancellationToken);
        return postponed.ModifiedCount == 1;
    }
}
