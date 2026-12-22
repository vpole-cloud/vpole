// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using Pole.Actors;

namespace Pole.ASP.Helpers;

public static class ActorHttpProblemMappings
{
    /// <summary>
    ///     A command shared by several entry points can end this way for any of them. A signed-in user never declines.
    /// </summary>
    public static HttpProblem MapActorDeclined(ActorDeclined _) => new(
        (int)HttpStatusCode.Conflict,
        PoleProblemTypeId.FromCode("actor.declined"),
        "The actor can no longer make this change",
        "actor.declined");
}
