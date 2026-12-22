// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pole.Actors;

namespace Pole.ASP.Helpers;

/// <summary>
///     Establishes the actor of every request scope: the signed-in user, or <see cref="AnonymousActor" /> without one.
///     It runs after authentication.
/// </summary>
public sealed class UserActorMiddleware(
    RequestDelegate next
)
{
    public Task InvokeAsync(HttpContext httpContext, ActorContext actors)
    {
        actors.Establish(httpContext.User.ToActor());
        return next(httpContext);
    }
}

public static class UserActorExtensions
{
    extension(ClaimsPrincipal principal)
    {
        /// <summary>The authenticated user, or an anonymous actor without authentication or a user ID claim.</summary>
        public Actor ToActor()
        {
            var userId = principal.FindFirst(Claims.UserId)?.Value;
            if (principal.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(userId))
                return new AnonymousActor();

            var email = principal.FindFirst(Claims.Email)?.Value;
            return new UserActor(
                userId,
                string.IsNullOrWhiteSpace(email) ? null : email,
                principal.HasClaim(claim => claim.Type == Claims.Roles && claim.Value == Roles.Admin));
        }
    }

    extension(IServiceCollection services)
    {
        /// <summary>Registers the scoped actor context. An entry point establishes the actor of its scope.</summary>
        public IServiceCollection AddActorContext()
        {
            services.TryAddScoped<ActorContext>();
            services.TryAddScoped<IActorContext>(provider => provider.GetRequiredService<ActorContext>());
            return services;
        }
    }
}
