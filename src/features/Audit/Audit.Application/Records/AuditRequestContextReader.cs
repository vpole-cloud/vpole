// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Pole.ASP.Helpers;
using Pole.Features.Audit.Contracts;

namespace Pole.Features.Audit.Application.Records;

/// <summary>
///     Reads the request context of a record from the current HTTP request. Only user and credential actors act
///     through a request of their own; automation, system and consumer records get none, even when background work
///     still sees the request that started it.
/// </summary>
internal sealed class AuditRequestContextReader(
    IHttpContextAccessor httpContextAccessor,
    AuditSettings settings
)
{
    public const int UserAgentMaximumLength = 256;
    public const int SessionIdMaximumLength = 128;

    public AuditRequestContextRecord? Read(AuditActor actor)
    {
        if (!settings.RecordRequestContext || actor is not (AuditUserActor or AuditCredentialActor) ||
            httpContextAccessor.HttpContext is not { } context)
            return null;

        var address = context.Connection.RemoteIpAddress;
        if (address is { IsIPv4MappedToIPv6: true })
            address = address.MapToIPv4();
        var record = new AuditRequestContextRecord(
            address?.ToString(),
            Text(context.Request.Headers.UserAgent.ToString(), UserAgentMaximumLength),
            actor is AuditUserActor user ? SessionId(context.User, user) : null);
        return record is { ClientAddress: null, UserAgent: null, SessionId: null } ? null : record;
    }

    /// <summary>The session of the signed-in user, only when that user is the record's actor.</summary>
    private static string? SessionId(ClaimsPrincipal principal, AuditUserActor actor) =>
        string.Equals(principal.FindFirstValue(Claims.UserId), actor.UserId, StringComparison.Ordinal)
            ? Text(principal.FindFirstValue(Claims.SessionId), SessionIdMaximumLength)
            : null;

    /// <summary>Client-supplied text without control characters, shortened to its limit.</summary>
    private static string? Text(string? value, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var text = new string(value.Where(character => !char.IsControl(character)).ToArray()).Trim();
        if (text.Length == 0)
            return null;
        return text.Length <= maximumLength ? text : text[..maximumLength];
    }
}
