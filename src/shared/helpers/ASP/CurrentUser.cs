// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;
using Microsoft.AspNetCore.Http;

namespace Pole.ASP.Helpers;

/// <summary>
///     The signed-in user of a request. Bind it as an endpoint or <c>[AsParameters]</c> member in C# or F#
///     handlers and pass it explicitly to workflows that record who acted. A missing user ID returns 401;
///     the email claim is optional.
/// </summary>
public sealed record CurrentUser(
    string UserId,
    string? Email
)
{
    public static ValueTask<CurrentUser> BindAsync(HttpContext context, ParameterInfo parameter)
    {
        var userId = context.User.FindFirst(Claims.UserId)?.Value;
        if (string.IsNullOrWhiteSpace(userId))
            throw new BadHttpRequestException(
                $"Required claim '{Claims.UserId}' is missing.",
                StatusCodes.Status401Unauthorized);

        var email = context.User.FindFirst(Claims.Email)?.Value;
        return ValueTask.FromResult(new CurrentUser(userId, string.IsNullOrWhiteSpace(email) ? null : email));
    }
}
