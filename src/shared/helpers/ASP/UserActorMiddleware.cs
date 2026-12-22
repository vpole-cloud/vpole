// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pole.Actors;

namespace Pole.ASP.Helpers;

/// <summary>
///     Makes the signed-in user the actor of the request scope. It runs after authentication. An anonymous request,
///     also one that carries only a deployment token, has no actor.
/// </summary>
public sealed class UserActorMiddleware(
    RequestDelegate next
)
{
    public Task InvokeAsync(HttpContext httpContext, ActorContext actors)
    {
        if (httpContext.User.ToUserActor() is { } user)
            actors.Establish(user);
        return next(httpContext);
    }
}

public static class UserActorExtensions
{
    extension(ClaimsPrincipal principal)
    {
        /// <summary>The authenticated user, or null without authentication or without a user ID claim.</summary>
        public UserActor? ToUserActor()
        {
            var userId = principal.FindFirst(Claims.UserId)?.Value;
            if (principal.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(userId))
                return null;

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
