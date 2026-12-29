// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Pole.Actors;
using Pole.ASP.Helpers;

namespace Pole.Tests.Integration.Infrastructure;

internal static class UserScopeExtensions
{
    /// <summary>Makes the scope act for this user, as the middleware does for an HTTP request.</summary>
    public static void ActAs(this IServiceProvider scope, CurrentUser user) => scope.GetRequiredService<ActorContext>()
        .Establish(new UserActor(user.UserId, user.Email, IsPlatformAdministrator: false));
}
