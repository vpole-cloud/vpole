// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Pole.Testing;

namespace Pole.Tests.E2E.Infrastructure;

internal static partial class PhaseRequestEvidence
{
    [GeneratedRegex(@"\A[a-z][a-z0-9-]{0,63}(?:\.[a-z0-9-]{1,64}){1,4}\z")]
    private static partial Regex StableCode { get; }

    /// <summary>Problem responses carry a fixed code next to free text; only the code may leave the body.</summary>
    internal static bool IsProblem(int status, string? mediaType) => status >= 400 &&
        mediaType?.StartsWith("application/problem+json", StringComparison.OrdinalIgnoreCase) == true;

    internal static string? ProblemCode(string problem)
    {
        try
        {
            using var document = JsonDocument.Parse(problem);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String &&
                code.GetString() is { } value && StableCode.IsMatch(value)
                    ? value
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static void Record(
        TestPhaseJournal? journal,
        TestPhase phase,
        Uri? uri,
        long request,
        int? status = null,
        string? code = null)
    {
        if (journal is null || uri is null)
            return;
        // Relative API paths use a fixed synthetic origin only for parsing; origins are never recorded.
        if (!uri.IsAbsoluteUri)
            uri = new Uri(new Uri("https://evidence.invalid"), uri);
        if (!uri.AbsolutePath.StartsWith("/api/v1/", StringComparison.Ordinal))
            return;
        var path = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var query = QueryHelpers.ParseQuery(uri.Query);
        journal.Record(
            phase,
            resourceId: path.Length > 3 ? path[3] : null,
            instanceUid: query.TryGetValue("instanceUid", out var uid) ? uid.ToString() : null,
            container: query.TryGetValue("container", out var container) ? container.ToString() : null,
            request: request,
            status: status,
            revision: query.TryGetValue("expectedRevision", out var revision) && long.TryParse(
                revision.ToString(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var number) && number > 0
                ? number
                : null,
            code: code);
    }
}
