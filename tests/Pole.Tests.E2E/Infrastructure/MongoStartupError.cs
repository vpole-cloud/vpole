// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;

namespace Pole.Tests.E2E.Infrastructure;

internal sealed record MongoStartupError(
    long EventId,
    int? Code,
    string Cause
)
{
    private const string Unavailable = "MongoDB native error details unavailable.";

    // WiredTiger reports the number of the operating system's error in this event.
    private const long StorageEngineError = 22435;

    // A live log does not end by itself, so related errors get only a moment after the first one.
    private static readonly TimeSpan RelatedErrors = TimeSpan.FromMilliseconds(250);

    /// <summary>Waits up to the limit for the first error, because the log can arrive after the container has exited.</summary>
    internal static async Task<string> DescribeAsync(IAsyncEnumerable<string> log, TimeSpan limit)
    {
        var errors = new List<MongoStartupError>();
        using var timeout = new CancellationTokenSource(limit);
        try
        {
            var inspected = 0;
            await foreach (var line in log.WithCancellation(timeout.Token))
            {
                if (Parse(line) is { } error && !errors.Contains(error))
                {
                    errors.Add(error);
                    if (errors.Count == 1)
                        timeout.CancelAfter(RelatedErrors);
                }

                if (++inspected >= 2_000 || errors.Count >= 8)
                    break;
            }
        }
        catch (Exception)
        {
            // Diagnostic failure must neither hide the startup error nor expose exception payloads.
        }

        return errors.Count == 0 ? Unavailable : string.Join("; ", errors);
    }

    // Resource logs can contain credentials. Only numeric IDs and fixed categories leave this parser.
    internal static MongoStartupError? Parse(string line)
    {
        if (line.Length > 16_384)
            return null;
        var envelope = LifecycleEvidence.AspireEnvelope.Match(line);
        if (envelope.Success)
            line = envelope.Groups["message"].Value;
        try
        {
            using var document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 16 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("s", out var severity) ||
                severity.ValueKind != JsonValueKind.String || severity.GetString() is not ("E" or "F") ||
                !root.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number ||
                !id.TryGetInt64(out var eventId))
                return null;

            int? code = null;
            var cause = "unclassified";
            if (root.TryGetProperty("attr", out var attributes) && attributes.ValueKind == JsonValueKind.Object &&
                attributes.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.Object)
                {
                    if (error.TryGetProperty("code", out var errorCode) &&
                        errorCode.ValueKind == JsonValueKind.Number && errorCode.TryGetInt32(out var value))
                        code = value;
                    if (error.TryGetProperty("errmsg", out var message) && message.ValueKind == JsonValueKind.String)
                        cause = Classify(message.GetString()!);
                }
                else if (error.ValueKind == JsonValueKind.String)
                {
                    cause = Classify(error.GetString()!);
                }
                else if (error.ValueKind == JsonValueKind.Number && error.TryGetInt32(out var number))
                {
                    code = number;
                    if (eventId == StorageEngineError)
                        cause = number switch
                        {
                            13 => "permission-denied",
                            28 => "disk-full",
                            _ => cause,
                        };
                }
            }

            return new MongoStartupError(eventId, code, cause);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Classify(string error) => error switch
    {
        _ when error.Contains("Address already in use", StringComparison.OrdinalIgnoreCase) => "address-in-use",
        _ when error.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) => "permission-denied",
        _ when error.Contains("No space left on device", StringComparison.OrdinalIgnoreCase) => "disk-full",
        _ when error.Contains("Cannot assign requested address", StringComparison.OrdinalIgnoreCase) =>
            "address-unavailable",
        _ => "unclassified",
    };

    public override string ToString() =>
        $"MongoDB error: event={EventId}, code={Code?.ToString() ?? "none"}, cause={Cause}";
}
