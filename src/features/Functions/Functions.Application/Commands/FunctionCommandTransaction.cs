// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Domain;
using Pole.Features.Quotas.Contracts;

namespace Pole.Features.Functions.Application.Commands;

internal sealed record FunctionUsageChange(
    string TenantId,
    string FunctionAppId,
    QuotaMutation<FunctionQuotaAllocation> Mutation
);

/// <summary>One transaction of a Functions command: the actor, the write, the quota and the audit record.</summary>
internal sealed class FunctionCommandTransaction(
    IQuotaUsageReservation quotas,
    IActorCommandTransaction transaction
)
{
    public async Task<FunctionCommandOutcome> RunAsync(
        FunctionUsageChange change,
        Func<IClientSessionHandle, CancellationToken, Task<FunctionStepOutcome>> write,
        CancellationToken cancellationToken)
    {
        var reserved = await quotas.ReserveAsync(
            new ReserveQuotaUsageRequest<FunctionQuotaAllocation>(
                change.TenantId,
                FunctionAppQuotaResourceKey.Create(change.FunctionAppId),
                change.Mutation),
            cancellationToken);
        if (reserved is QuotaReservationError denied)
            return new FunctionCommandError(new QuotaExecutionError(denied));

        await using var usage = (ReservedQuotaUsage)reserved.Value;
        return await transaction.RunAsync<FunctionCommandOutcome>(
            async (session, token) =>
            {
                var written = await write(session, token);
                if (written is FunctionCommandError error)
                    return Refused(error);
                if (await usage.ApplyAsync(session, token) is QuotaReservationCommitError notApplied)
                    return Refused(new FunctionCommandError(new QuotaExecutionError(notApplied)));

                var placed = (PlacedFunctionApp)written.Value;
                return Saved(
                    placed,
                    placed.AuditEntry is { } entry
                        ? new ActorMutation(change.TenantId, [entry])
                        : new ActorMutation(change.TenantId, [], ChangedWithoutEntry: true));
            },
            declined => new FunctionCommandError(declined),
            cancellationToken);
    }

    /// <summary>Checks and records the actor of a command that has nothing to change.</summary>
    public Task<FunctionCommandOutcome> RunUnchangedAsync(
        string tenantId,
        Func<IClientSessionHandle, CancellationToken, Task<FunctionStepOutcome>> keep,
        CancellationToken cancellationToken) => transaction.RunAsync<FunctionCommandOutcome>(
        async (session, token) => await keep(session, token) switch
        {
            PlacedFunctionApp placed => Saved(placed, new ActorMutation(tenantId, [])),
            FunctionCommandError error => Refused(error),
        },
        declined => new FunctionCommandError(declined),
        cancellationToken);

    private static ActorCommandStep<FunctionCommandOutcome> Saved(PlacedFunctionApp placed, ActorMutation mutation) =>
        new ActorCommandWritten<FunctionCommandOutcome>(
            new FunctionAppSaved(
                placed.App.Id,
                placed.Revision?.Id,
                placed.Revision?.RevisionNumber ?? 0,
                placed.Placement),
            mutation);

    private static ActorCommandStep<FunctionCommandOutcome> Refused(FunctionCommandError error) =>
        new ActorCommandRefused<FunctionCommandOutcome>(error);
}
