// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Actors;

/// <summary>The actor of the current scope, or null when nobody is signed in and no worker set one.</summary>
public interface IActorContext
{
    Actor? Current { get; }
}

/// <summary>Holds the actor of one scope. Only the entry point that creates the scope establishes it.</summary>
public sealed class ActorContext : IActorContext
{
    public Actor? Current { get; private set; }

    /// <summary>
    ///     Sets the actor once. A scope never changes its identity: work for another actor needs its own scope.
    /// </summary>
    public void Establish(Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (Current is not null && Current != actor)
            throw new InvalidOperationException("This scope already acts for another actor.");
        Current = actor;
    }
}
