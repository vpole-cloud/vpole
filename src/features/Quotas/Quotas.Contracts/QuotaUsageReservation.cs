// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Quotas.Primitives;

namespace Pole.Features.Quotas.Contracts;

public sealed record ReserveQuotaUsageRequest<TSpec>(
    string TenantId,
    QuotaResourceKey ResourceKey,
    QuotaMutation<TSpec> Mutation
);

public union ReserveQuotaUsageOutcome(ReservedQuotaUsage, QuotaReservationError);

/// <summary>
///     Admits a usage change before the transaction that persists it. Only growing usage is reserved, in a transaction
///     of its own, so a scope that joined another transaction may only keep or release usage.
/// </summary>
public interface IQuotaUsageReservation
{
    /// <exception cref="InvalidOperationException">Usage would grow inside a joined transaction.</exception>
    Task<ReserveQuotaUsageOutcome> ReserveAsync<TSpec>(
        ReserveQuotaUsageRequest<TSpec> request,
        CancellationToken cancellationToken);
}

public sealed record QuotaUsageApplied;

public union ApplyQuotaUsageOutcome(QuotaUsageApplied, QuotaReservationCommitError);

/// <summary>
///     An admitted usage change. Apply it in every attempt of the resource's transaction and dispose it after the
///     transaction ends: a reservation that no transaction committed is then given back.
/// </summary>
public abstract class ReservedQuotaUsage : IAsyncDisposable
{
    public abstract Task<ApplyQuotaUsageOutcome> ApplyAsync(
        IClientSessionHandle session,
        CancellationToken cancellationToken);

    public abstract ValueTask DisposeAsync();
}
