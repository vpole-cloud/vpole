// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Audit.Contracts;
using Pole.Features.Quotas.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application.Commands;

internal sealed record WebServiceUsageChange(
    string TenantId,
    string WebServiceId,
    QuotaMutation<WebServiceQuotaInput> Mutation
);

/// <summary>
///     The transaction of a command: its writes, the audit record of its actor and the admitted quota are stored
///     together or not at all.
/// </summary>
internal sealed class WebServiceCommandTransaction(
    IQuotaUsageReservation quotas,
    IActorCommandTransaction transaction
)
{
    public async Task<WebServiceCommandOutcome> RunAsync(
        WebServiceUsageChange change,
        Func<IClientSessionHandle, CancellationToken, Task<WebServiceStepOutcome>> write,
        CancellationToken cancellationToken)
    {
        var reserved = await quotas.ReserveAsync(
            new ReserveQuotaUsageRequest<WebServiceQuotaInput>(
                change.TenantId,
                WebServiceQuotaResourceKey.Create(change.WebServiceId),
                change.Mutation),
            cancellationToken);
        if (reserved is QuotaReservationError denied)
            return new WebServiceCommandError(new QuotaExecutionError(denied));

        await using var usage = (ReservedQuotaUsage)reserved.Value;
        return await transaction.RunAsync<WebServiceCommandOutcome>(
            async (session, token) =>
            {
                var written = await write(session, token);
                if (written is WebServiceCommandError error)
                    return Refused(error);
                if (await usage.ApplyAsync(session, token) is QuotaReservationCommitError notApplied)
                    return Refused(new WebServiceCommandError(new QuotaExecutionError(notApplied)));

                var placed = (PlacedWebService)written.Value;
                return Saved(
                    placed,
                    placed.AuditEntry is { } entry
                        ? new ActorMutation(change.TenantId, [entry])
                        : new ActorMutation(change.TenantId, [], ChangedWithoutEntry: true));
            },
            declined => new WebServiceCommandError(declined),
            cancellationToken);
    }

    /// <summary>Checks and records the actor of a command that has nothing to change.</summary>
    public Task<WebServiceCommandOutcome> RunUnchangedAsync(
        string tenantId,
        Func<IClientSessionHandle, CancellationToken, Task<WebServiceStepOutcome>> keep,
        CancellationToken cancellationToken) => transaction.RunAsync<WebServiceCommandOutcome>(
        async (session, token) => await keep(session, token) switch
        {
            PlacedWebService placed => Saved(placed, new ActorMutation(tenantId, [])),
            WebServiceCommandError error => Refused(error),
        },
        declined => new WebServiceCommandError(declined),
        cancellationToken);

    private static ActorCommandStep<WebServiceCommandOutcome> Saved(PlacedWebService placed, ActorMutation mutation) =>
        new ActorCommandWritten<WebServiceCommandOutcome>(
            new WebServiceSaved(placed.Service.Id, placed.Service.ActiveRevision, placed.Placement),
            mutation);

    private static ActorCommandStep<WebServiceCommandOutcome> Refused(WebServiceCommandError error) =>
        new ActorCommandRefused<WebServiceCommandOutcome>(error);
}
