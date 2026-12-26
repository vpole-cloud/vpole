// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.RegularExpressions;

namespace Pole.Features.WebServices.Domain;

/// <summary>Where the pods serve Prometheus metrics. The setting describes a port and opens nothing.</summary>
public sealed partial record WebServiceMetrics(
    int Port,
    string Path
)
{
    public const string DefaultPath = "/metrics";
    public const int MaximumPathLength = 200;

    public static bool IsValidPath(string? path) =>
        path is { Length: <= MaximumPathLength } && PathPattern().IsMatch(path);

    /// <summary>A URL path without a query, because the whole value is used as a path.</summary>
    [GeneratedRegex(@"^/[A-Za-z0-9\-._~!$&'()*+,;=:@%/]*\z")]
    private static partial Regex PathPattern();
}
