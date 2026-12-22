// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Audit.Contracts;

namespace Pole.Features.Audit.Application.Records;

/// <summary>A signed-in user needs no authority beyond the pipeline's check and leaves tenant audit records.</summary>
internal sealed class UserActorTransaction(
    IActorContext actors,
    AppendTenantAuditRecords appendAuditRecords
) : IActorTransaction
{
    public Task<EnterActorOutcome> EnterAsync(IClientSessionHandle session, CancellationToken cancellationToken)
    {
        _ = User();
        return Task.FromResult<EnterActorOutcome>(new ActorEntered());
    }

    public async Task<CompleteActorOutcome> CompleteAsync(
        ActorMutation mutation,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var user = User();
        var actor = new AuditUserActor(user.UserId, user.Email);
        await appendAuditRecords(
            mutation.Entries
                .Select(entry => new AppendTenantAuditRecordRequest(
                    mutation.TenantId,
                    entry.ActionId,
                    actor,
                    entry.Subjects,
                    entry.Changes))
                .ToArray(),
            session,
            cancellationToken);
        return new ActorCompleted();
    }

    private UserActor User() => actors.Current as UserActor ??
        throw new InvalidOperationException("The command's scope has no user actor to record.");
}
