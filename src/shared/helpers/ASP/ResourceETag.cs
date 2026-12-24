// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Pole.ASP.Helpers;

/// <summary>One revision of one resource. The ID tells it from another resource that later gets the same name.</summary>
public sealed record ResourceVersion(
    string Id,
    long Revision
);

/// <summary>
///     A resource's version as an HTTP entity tag. A client sends the tag it read back in <c>If-Match</c>, so its change is
///     refused when somebody else changed or replaced the resource in between.
/// </summary>
public static class ResourceETag
{
    public const string IfMatch = "If-Match";

    public static IResult WithETag(this IResult result, ResourceVersion version) => new TaggedResult(result, version);

    /// <summary>
    ///     The versions that an <c>If-Match</c> header accepts. Null when there is no header or it is <c>*</c>, which accept
    ///     any version. A tag that no version can have, or a header that cannot be read, accepts none: a condition that the
    ///     client asked for is never ignored.
    /// </summary>
    public static ImmutableHashSet<ResourceVersion>? ParseIfMatch(string? header)
    {
        if (header is null)
            return null;
        if (!EntityTagHeaderValue.TryParseStrictList([header], out var tags))
            return [];
        if (tags is [var only] && only.Equals(EntityTagHeaderValue.Any))
            return null;
        // "*" stands alone; next to other tags the header is invalid.
        if (tags.Contains(EntityTagHeaderValue.Any))
            return [];

        return [.. tags.Where(tag => !tag.IsWeak).Select(Parse).OfType<ResourceVersion>()];
    }

    private static ResourceVersion? Parse(EntityTagHeaderValue tag)
    {
        var value = tag.Tag.AsSpan().Trim('"');
        var separator = value.LastIndexOf('.');
        return separator > 0 && long.TryParse(
            value[(separator + 1)..],
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out var revision)
            ? new ResourceVersion(value[..separator].ToString(), revision)
            : null;
    }

    private sealed class TaggedResult(
        IResult result,
        ResourceVersion version
    ) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.ETag = string.Create(
                CultureInfo.InvariantCulture,
                $"\"{version.Id}.{version.Revision}\"");
            return result.ExecuteAsync(httpContext);
        }
    }
}
