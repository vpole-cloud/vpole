// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Actors;

/// <summary>
///     The actor of the current scope. Every entry point that sends commands establishes one, also for an anonymous
///     request, so reading a missing actor throws: the scope was composed incorrectly.
/// </summary>
public interface IActorContext
{
    Actor Current { get; }
}

/// <summary>Holds the actor of one scope. Only the entry point that creates the scope establishes it.</summary>
public sealed class ActorContext : IActorContext
{
    private Actor? established;

    public Actor Current => established ??
        throw new InvalidOperationException("No entry point established the actor of this scope.");

    /// <summary>
    ///     Sets the actor once. A scope never changes its identity: work for another actor needs its own scope.
    /// </summary>
    public void Establish(Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (established is not null && established != actor)
            throw new InvalidOperationException("This scope already acts for another actor.");
        established = actor;
    }
}
