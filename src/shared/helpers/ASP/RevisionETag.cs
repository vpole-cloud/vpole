// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Pole.ASP.Helpers;

/// <summary>
///     A resource's revision as an HTTP entity tag. A client sends the tag it read back in <c>If-Match</c>, so its
///     change is refused when somebody else changed the resource in between.
/// </summary>
public static class RevisionETag
{
    public const string IfMatch = "If-Match";

    public static IResult WithRevisionETag(this IResult result, long revision) =>
        new RevisionTaggedResult(result, revision);

    /// <summary>
    ///     The revisions that an <c>If-Match</c> header accepts. Null when there is no header or it accepts any revision.
    ///     A tag that no revision can have, or a header that cannot be read, accepts none: a condition that the client
    ///     asked for is never ignored.
    /// </summary>
    public static ImmutableHashSet<long>? ParseIfMatch(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
            return null;
        if (!EntityTagHeaderValue.TryParseStrictList([header], out var tags))
            return [];
        if (tags.Contains(EntityTagHeaderValue.Any))
            return null;

        return
        [
            .. tags.Where(tag => !tag.IsWeak)
                .Select(tag => long.TryParse(
                    tag.Tag.AsSpan().Trim('"'),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var revision)
                    ? revision
                    : (long?)null)
                .OfType<long>(),
        ];
    }

    private static string Format(long revision) => string.Create(CultureInfo.InvariantCulture, $"\"{revision}\"");

    private sealed class RevisionTaggedResult(
        IResult result,
        long revision
    ) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.ETag = Format(revision);
            return result.ExecuteAsync(httpContext);
        }
    }
}
