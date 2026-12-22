// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Actors;

/// <summary>
///     Who a dependency-injection scope acts for. The hierarchy is open: a feature that runs commands without an
///     HTTP user adds its own actor. Code that does not know an actor must refuse it, never treat it as a user.
/// </summary>
public abstract record Actor;

/// <summary>The signed-in user of an HTTP request. The email is optional.</summary>
public sealed record UserActor(
    string UserId,
    string? Email,
    bool IsPlatformAdministrator
) : Actor;

/// <summary>
///     An HTTP request without an identified user: nobody is signed in, or the token has no user ID. A deployment token
///     also arrives this way, because its command checks the token itself.
/// </summary>
public sealed record AnonymousActor : Actor;

/// <summary>
///     The actor refused to take part in a command's transaction, for example because its authority ended. The command
///     aborts and returns this value; the entry point that created the actor knows the concrete reason.
/// </summary>
public abstract record ActorDeclined;
