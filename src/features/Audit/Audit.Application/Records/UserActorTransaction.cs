// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Audit.Contracts;

namespace Pole.Features.Audit.Application.Records;

internal sealed class UserActorTransactions(
    AppendTenantAuditRecords appendAuditRecords
) : IActorTransactionFactory
{
    public IActorTransaction? Create(Actor actor) =>
        actor is UserActor user ? new UserActorTransaction(user, appendAuditRecords) : null;
}

/// <summary>A signed-in user needs no authority beyond the pipeline's check and leaves tenant audit records.</summary>
internal sealed class UserActorTransaction(
    UserActor user,
    AppendTenantAuditRecords appendAuditRecords
) : IActorTransaction
{
    public Task<EnterActorOutcome> EnterAsync(IClientSessionHandle session, CancellationToken cancellationToken) =>
        Task.FromResult<EnterActorOutcome>(new ActorEntered());

    public async Task<CompleteActorOutcome> CompleteAsync(
        ActorMutation mutation,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        await appendAuditRecords(
            mutation.RecordsOf(new AuditUserActor(user.UserId, user.Email)),
            session,
            cancellationToken);
        return new ActorCompleted();
    }
}
