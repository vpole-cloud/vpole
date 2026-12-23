// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Database;
using Pole.Features.Quotas.Contracts;

namespace Pole.Features.Quotas.Application.Services;

/// <summary>Reserves usage, then applies it and the caller's mutation in one transaction of its own.</summary>
internal sealed class QuotaAdmissionExecutor(
    MongoRunTransaction runMongoTransaction,
    CommandTransactions commandTransactions,
    IQuotaUsageReservation quotas
) : IQuotaAdmissionExecutor
{
    public async Task<TOutcome> ExecuteOutcomeAsync<TSpec, TOutcome>(
        ExecuteQuotaAdmissionRequest<TSpec, TOutcome> request,
        CancellationToken cancellationToken = default)
        where TOutcome : notnull
    {
        ArgumentNullException.ThrowIfNull(request.QuotaError);
        ArgumentNullException.ThrowIfNull(request.MutationCallback);
        if (commandTransactions.IsJoined)
            throw new InvalidOperationException(
                "The quota executor opens its own transaction and cannot run in a scope that joined another one.");

        return await quotas.ReserveAsync(
                new ReserveQuotaUsageRequest<TSpec>(request.TenantId, request.ResourceKey, request.Mutation),
                cancellationToken) switch
            {
                ReservedQuotaUsage usage => await MutateAsync(request, usage, cancellationToken),
                QuotaReservationError denied => request.QuotaError(new QuotaExecutionError(denied)),
            };
    }

    private async Task<TOutcome> MutateAsync<TSpec, TOutcome>(
        ExecuteQuotaAdmissionRequest<TSpec, TOutcome> request,
        ReservedQuotaUsage reserved,
        CancellationToken cancellationToken)
        where TOutcome : notnull
    {
        await using var usage = reserved;
        return await runMongoTransaction.InvokeOutcomeAsync<TOutcome>(
            async (transaction, transactionCancellationToken) =>
            {
                if (await usage.ApplyAsync(transaction.Session, transactionCancellationToken) is
                    QuotaReservationCommitError unavailable)
                    return transaction.Abort(request.QuotaError(new QuotaExecutionError(unavailable)));

                return await request.MutationCallback(
                        new QuotaAdmissionTransactionContext<TOutcome>(transaction.Session),
                        transactionCancellationToken) switch
                    {
                        QuotaAdmissionTransactionCommit<TOutcome> commit => transaction.Commit(commit.Outcome),
                        QuotaAdmissionTransactionAbort<TOutcome> abort => transaction.Abort(abort.Outcome),
                    };
            },
            cancellationToken: cancellationToken);
    }
}
