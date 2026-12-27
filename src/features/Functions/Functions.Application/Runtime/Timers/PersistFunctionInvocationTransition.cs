// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Functions.Application.Mongo;
using Pole.Features.Functions.Domain;

namespace Pole.Features.Functions.Application.Runtime.Timers;

public delegate Task<bool> PersistFunctionInvocationTransition(
    FunctionInvocation current,
    FunctionInvocation next,
    FunctionMeterEvent? meter,
    CancellationToken cancellationToken = default);

public sealed class MongoPersistFunctionInvocationTransition(
    MongoRunTransaction transactions,
    IMongoCollection<FunctionInvocation> functionInvocations,
    IMongoCollection<FunctionMeterEvent> functionMeterEvents
)
{
    public async Task<bool> InvokeAsync(
        FunctionInvocation current,
        FunctionInvocation next,
        FunctionMeterEvent? meter,
        CancellationToken cancellationToken = default)
    {
        return await transactions.InvokeOutcomeAsync<bool>(
            async (transaction, transactionCancellationToken) =>
            {
                var replaced = await functionInvocations.ReplaceOneAsync(
                    transaction.Session,
                    FunctionInvocationTransitionFilters.CurrentLeasedAttempt(current),
                    next,
                    cancellationToken: transactionCancellationToken);
                if (replaced.ModifiedCount != 1)
                    return transaction.Commit(false);
                if (meter is not null)
                    await functionMeterEvents.InsertOneAsync(
                        transaction.Session,
                        meter,
                        cancellationToken: transactionCancellationToken);
                return transaction.Commit(true);
            },
            cancellationToken);
    }
}
