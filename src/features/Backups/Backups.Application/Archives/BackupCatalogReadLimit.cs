// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Threading.RateLimiting;

namespace Pole.Features.Backups.Application.Archives;

/// <summary>
///     Limits how many catalogs one tenant reads at the same time in this process, because a read keeps answers of the
///     tenant's storage in memory. More reads wait for their turn; other tenants do not wait for them.
/// </summary>
public sealed class BackupCatalogReadLimit : IDisposable
{
    public const int ReadsPerTenant = 2;
    public const int WaitingPerTenant = 20;

    // A restore job waits too and keeps its worker, so the wait is shorter than a read.
    private static readonly TimeSpan MaximumWait = TimeSpan.FromSeconds(10);

    private readonly PartitionedRateLimiter<string> _reads = PartitionedRateLimiter.Create<string, string>(tenantId =>
        RateLimitPartition.GetConcurrencyLimiter(
            tenantId,
            _ => new ConcurrencyLimiterOptions
            {
                PermitLimit = ReadsPerTenant,
                QueueLimit = WaitingPerTenant,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst
            }));

    /// <summary>
    ///     The turn of a read until it is disposed, or null when too many reads already wait or the turn does not come
    ///     in time.
    /// </summary>
    public async Task<RateLimitLease?> WaitAsync(string tenantId, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(MaximumWait);
        try
        {
            var turn = await _reads.AcquireAsync(tenantId, permitCount: 1, deadline.Token);
            return turn.IsAcquired ? turn : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    public void Dispose() => _reads.Dispose();
}
