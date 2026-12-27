// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Quotas.Application.Common;
using Pole.Features.Quotas.Application.Reservations;
using Pole.Features.Quotas.Application.Usage;
using Pole.Features.Quotas.Contracts;

namespace Pole.Features.Quotas.Application.Services;

internal sealed class QuotaUsageReservation(
    QuotaCatalog catalog,
    CommandTransactions transactions,
    ReserveQuotaReservation reserve,
    CommitQuotaReservation commit,
    CancelQuotaReservation cancel,
    ApplyQuotaUsageDelta applyDelta,
    ILogger<QuotaUsageReservation> logger
) : IQuotaUsageReservation
{
    public async Task<ReserveQuotaUsageOutcome> ReserveAsync<TSpec>(
        ReserveQuotaUsageRequest<TSpec> request,
        CancellationToken cancellationToken)
    {
        var delta = CalculateDelta(request.Mutation);
        var growth = QuotaDelta.PositivePart(delta);
        var release = QuotaDelta.NegativePart(delta);
        if (growth.IsEmpty)
            return new Reserved(this, request.TenantId, null, release);

        if (transactions.IsJoined)
            throw new InvalidOperationException("Quota usage cannot grow inside a joined transaction.");

        return await reserve(
                request.TenantId,
                growth,
                request.ResourceKey,
                request.Mutation is CreateQuotaMutation<TSpec>,
                cancellationToken) switch
            {
                QuotaReservationLease lease => new Reserved(this, request.TenantId, lease.ReservationId, release),
                QuotaExceeded error => new QuotaReservationError(error),
                QuotaReservationConflict error => new QuotaReservationError(error),
            };
    }

    private QuotaDelta CalculateDelta<TSpec>(QuotaMutation<TSpec> mutation) => mutation switch
    {
        CreateQuotaMutation<TSpec> create => catalog.Calculate(create.Spec),
        UpdateQuotaMutation<TSpec> update => QuotaDelta.Difference(
            catalog.Calculate(update.NextSpec),
            catalog.Calculate(update.PreviousSpec)),
        DeleteQuotaMutation<TSpec> delete => QuotaDelta.Difference(QuotaDelta.Empty, catalog.Calculate(delete.Spec)),
        _ => throw new InvalidOperationException($"Unknown quota mutation type '{mutation.GetType().FullName}'."),
    };

    private async Task<ApplyQuotaUsageOutcome> ApplyAsync(
        Reserved usage,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (usage.ReservationId is not null)
        {
            ApplyQuotaUsageOutcome charged = await commit(usage.ReservationId, session, cancellationToken) switch
            {
                QuotaReservationCommitted => new QuotaUsageApplied(),
                QuotaReservationNotFound error => new QuotaReservationCommitError(error),
                QuotaReservationCancelled error => new QuotaReservationCommitError(error),
                QuotaReservationExpired error => new QuotaReservationCommitError(error),
            };
            if (charged is QuotaReservationCommitError)
                return charged;
        }

        if (!usage.Release.IsEmpty)
            await applyDelta(usage.TenantId, usage.Release, session, cancellationToken);
        return new QuotaUsageApplied();
    }

    private async Task CancelBestEffortAsync(string reservationId)
    {
        try
        {
            await cancel(reservationId, CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Failed to cancel quota reservation {ReservationId} during compensation",
                reservationId);
        }
    }

    private sealed class Reserved(
        QuotaUsageReservation owner,
        string tenantId,
        string? reservationId,
        QuotaDelta release
    ) : ReservedQuotaUsage
    {
        public string TenantId => tenantId;
        public string? ReservationId => reservationId;
        public QuotaDelta Release => release;

        public override Task<ApplyQuotaUsageOutcome> ApplyAsync(
            IClientSessionHandle session,
            CancellationToken cancellationToken) => owner.ApplyAsync(this, session, cancellationToken);

        public override async ValueTask DisposeAsync()
        {
            if (reservationId is not null)
                await owner.CancelBestEffortAsync(reservationId);
        }
    }
}
