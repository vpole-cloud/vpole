// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Quotas.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Domain;

namespace Pole.Features.SeaweedFS.Application.Commands;

/// <summary>Runs the write of a command as its actor, for a creation together with the quota that it uses.</summary>
internal sealed class SeaweedFSCommandTransaction(
    IQuotaUsageReservation quotas,
    IActorCommandTransaction transaction
)
{
    public async Task<SeaweedFSCommandOutcome> CreateAsync(
        SeaweedFSDraft draft,
        Func<IClientSessionHandle, CancellationToken, Task<SeaweedFSStepOutcome>> write,
        CancellationToken cancellationToken)
    {
        var instance = draft.Instance;
        var charge = instance.QuotaCharge;
        var reserved = await quotas.ReserveAsync(
            new ReserveQuotaUsageRequest<SeaweedFSQuotaInput>(
                instance.TenantId,
                SeaweedFSQuotaResourceKey.Create(instance.Id),
                new CreateQuotaMutation<SeaweedFSQuotaInput>(
                    new SeaweedFSQuotaInput(charge.CpuMillis, charge.MemoryMi, charge.Instances, charge.StorageGb))),
            cancellationToken);
        if (reserved is QuotaReservationError denied)
            return new SeaweedFSCommandError(new QuotaExecutionError(denied));

        await using var usage = (ReservedQuotaUsage)reserved.Value;
        return await RunAsync(
            instance,
            async (session, token) =>
            {
                var written = await write(session, token);
                if (written is PlacedSeaweedFS &&
                    await usage.ApplyAsync(session, token) is QuotaReservationCommitError notApplied)
                    return new SeaweedFSCommandError(new QuotaExecutionError(notApplied));
                return written;
            },
            cancellationToken);
    }

    /// <summary>A change never moves quota: compute, mode and storage are fixed at creation.</summary>
    public Task<SeaweedFSCommandOutcome> RunAsync(
        SeaweedFSService instance,
        Func<IClientSessionHandle, CancellationToken, Task<SeaweedFSStepOutcome>> write,
        CancellationToken cancellationToken) => transaction.RunAsync<SeaweedFSCommandOutcome>(
        async (session, token) => await write(session, token) switch
        {
            PlacedSeaweedFS placed => new ActorCommandWritten<SeaweedFSCommandOutcome>(
                new SeaweedFSSaved(placed.Instance.Id, placed.Placement, placed.LostConnections),
                placed.AuditEntry is { } entry
                    ? new ActorMutation(instance.TenantId, [entry])
                    : new ActorMutation(instance.TenantId, [], ChangedWithoutEntry: placed.Changed)),
            SeaweedFSCommandError error => new ActorCommandRefused<SeaweedFSCommandOutcome>(error),
        },
        declined => new SeaweedFSCommandError(declined),
        cancellationToken);
}
