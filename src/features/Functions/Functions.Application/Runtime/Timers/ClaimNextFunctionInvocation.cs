// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Functions.Application.Mongo;
using Pole.Features.Functions.Domain;

namespace Pole.Features.Functions.Application.Runtime.Timers;

/// <summary>Claims the due run whose record has not changed for the longest time.</summary>
/// <remarks>
///     A record changes when the run is created, tried or recovered. So new runs and repeated tries line up behind a
///     waiting run, and only a finite number of runs can go before it.
/// </remarks>
public delegate Task<FunctionInvocation?> ClaimNextFunctionInvocation(
    string ownerId,
    int leaseSeconds,
    IReadOnlyCollection<string> excludedTenantIds,
    CancellationToken cancellationToken = default);

public sealed class MongoClaimNextFunctionInvocation(
    IMongoCollection<FunctionInvocation> functionInvocations,
    TimeProvider timeProvider
)
{
    public async Task<FunctionInvocation?> InvokeAsync(
        string ownerId,
        int leaseSeconds,
        IReadOnlyCollection<string> excludedTenantIds,
        CancellationToken cancellationToken = default)
    {
        for (var retry = 0; retry < 5; retry++)
        {
            var now = timeProvider.GetUtcNow();
            var candidate = await functionInvocations
                .Find(FunctionInvocationClaimFilters.ReadyAt(now, excludedTenantIds))
                .SortBy(invocation => invocation.UpdatedAtUtc)
                .FirstOrDefaultAsync(cancellationToken);
            if (candidate is null)
                return null;

            var leased = candidate.AcquireDispatchLease(
                ownerId,
                Guid.NewGuid().ToString("N"),
                now,
                now.AddSeconds(leaseSeconds));
            var replaced = await functionInvocations.ReplaceOneAsync(
                FunctionInvocationClaimFilters.CurrentCandidate(candidate),
                leased,
                cancellationToken: cancellationToken);
            if (replaced.ModifiedCount == 1)
                return leased;
        }

        return null;
    }
}
