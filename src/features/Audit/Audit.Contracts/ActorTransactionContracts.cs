// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Actors;

namespace Pole.Features.Audit.Contracts;

/// <summary>
///     The part the scope's actor takes in a command's transaction. A handler calls <see cref="EnterAsync" /> before its
///     writes and <see cref="CompleteAsync" /> after them, in the same transaction, so what the actor records commits or
///     aborts with the mutation. A handler that uses it does not need to know who the actor is.
/// </summary>
public interface IActorTransaction
{
    /// <summary>Confirms the actor's authority inside the transaction. Abort the transaction when it declines.</summary>
    Task<EnterActorOutcome> EnterAsync(IClientSessionHandle session, CancellationToken cancellationToken);

    /// <summary>
    ///     Records what the actor did. Call it once before the transaction commits, also when no field changed. Abort
    ///     the transaction when the actor declines.
    /// </summary>
    Task<CompleteActorOutcome> CompleteAsync(
        ActorMutation mutation,
        IClientSessionHandle session,
        CancellationToken cancellationToken);
}

/// <summary>
///     Creates the transaction part of one kind of actor. The feature that owns the actor registers a factory, which
///     returns null for every other actor.
/// </summary>
public interface IActorTransactionFactory
{
    IActorTransaction? Create(Actor actor);
}

public sealed record ActorEntered;

public union EnterActorOutcome(ActorEntered, ActorDeclined);

public sealed record ActorCompleted;

public union CompleteActorOutcome(ActorCompleted, ActorDeclined);

/// <summary>
///     The audit entries of a command's transaction. A command that changed no recorded field has none; it sets
///     <paramref name="ChangedWithoutEntry" /> when it still changed its resource, as the activation of a prepared one.
/// </summary>
public sealed record ActorMutation(
    string TenantId,
    IReadOnlyList<ActorAuditEntry> Entries,
    bool ChangedWithoutEntry = false
)
{
    public bool Changed => ChangedWithoutEntry || Entries.Count > 0;

    /// <summary>The audit records of these entries, all made by <paramref name="actor" />.</summary>
    public IReadOnlyList<AppendTenantAuditRecordRequest> RecordsOf(AuditActor actor) => Entries
        .Select(entry => new AppendTenantAuditRecordRequest(
            TenantId,
            entry.ActionId,
            actor,
            entry.Subjects,
            entry.Changes))
        .ToArray();
}

/// <summary>A tenant audit record without its actor, which the scope supplies. The first subject is the primary one.</summary>
public sealed record ActorAuditEntry(
    string ActionId,
    IReadOnlyList<AuditSubject> Subjects,
    IReadOnlyList<AuditChange> Changes
);
