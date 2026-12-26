// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.Functions.Domain;

namespace Pole.Features.Functions.Runtime.Gateway;

public sealed record FunctionHttpRouteNotFound;

/// <summary>The path exists on this listener, but only for other methods.</summary>
public sealed record FunctionHttpMethodNotAllowed(
    ImmutableArray<string> AllowedMethods
);

public union FunctionHttpRouteMatch(
    FunctionHttpRouteBinding,
    FunctionHttpMethodNotAllowed,
    FunctionHttpRouteNotFound);

public static class FunctionHttpRouteMatcher
{
    /// <summary>
    ///     A route with the other exposure counts as not found, so a listener never reveals what the other one serves.
    /// </summary>
    public static FunctionHttpRouteMatch Match(
        IEnumerable<FunctionHttpRouteBinding> routes,
        string handlerPath,
        string method,
        FunctionExposure exposure)
    {
        ArgumentNullException.ThrowIfNull(routes);
        var requestSegments = TrySplitRequest(handlerPath);
        if (requestSegments is null)
            return new FunctionHttpRouteNotFound();

        var onPath = routes
            .Where(route => route.Exposure == exposure && Matches(Split(route.HandlerRoute), requestSegments))
            .ToArray();
        if (onPath.Length == 0)
            return new FunctionHttpRouteNotFound();

        var match = onPath.Where(route => route.Methods.Contains(method, StringComparer.OrdinalIgnoreCase))
            .OrderBy(route => Specificity(route.HandlerRoute), StringComparer.Ordinal)
            .ThenBy(route => route.HandlerRoute, StringComparer.Ordinal)
            .FirstOrDefault();
        if (match is not null)
            return match;

        return new FunctionHttpMethodNotAllowed(
        [
            .. onPath.SelectMany(route => route.Methods)
                .Select(allowed => allowed.ToUpperInvariant())
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal),
        ]);
    }

    private static bool Matches(string[] template, string[] request)
    {
        if (template.Length != request.Length)
            return false;

        for (var index = 0; index < template.Length; index++)
        {
            var segment = template[index];
            if (IsParameter(segment))
                continue;
            if (!string.Equals(segment, request[index], StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    private static string[] Split(string path) => path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);

    private static string[]? TrySplitRequest(string path)
    {
        try
        {
            var segments = Split(path).Select(Uri.UnescapeDataString).ToArray();
            return segments.Any(segment =>
                segment is "." or ".." || segment.Contains('/') || segment.Contains('\\') ||
                segment.Any(char.IsControl))
                ? null
                : segments;
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    private static bool IsParameter(string segment) => segment.Length >= 3 && segment[0] == '{' && segment[^1] == '}';

    private static string Specificity(string route) =>
        string.Concat(Split(route).Select(segment => IsParameter(segment) ? '1' : '0'));
}
