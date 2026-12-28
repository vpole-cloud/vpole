// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Pole.Features.Telemetry.Contracts;

namespace Pole.Features.Telemetry.Runtime;

/// <summary>A line of a container, with the time that Kubernetes has written before it.</summary>
internal sealed record TelemetryLogLine(
    DateTime AtUtc,
    string Text
)
{
    public static TelemetryLogLine? Parse(string line)
    {
        var space = line.IndexOf(' ', StringComparison.Ordinal);
        if (space < 0 || !DateTimeOffset.TryParse(
                line.AsSpan(0, space),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var at))
            return null;
        // MongoDB keeps milliseconds. A more exact position would be before its own line, which would count again.
        var milliseconds = DateTimeOffset.FromUnixTimeMilliseconds(at.ToUnixTimeMilliseconds());
        return new TelemetryLogLine(milliseconds.UtcDateTime, line[(space + 1)..]);
    }
}

/// <summary>
///     What the log of the exporter says about the deliveries. The collector counts losses, but not why. The reason is only
///     in its messages, which can repeat an answer of a destination, so nothing of them is kept or logged.
/// </summary>
internal sealed partial class TelemetryDeliveryLog
{
    private readonly Dictionary<(string Destination, TelemetrySignalKind Signal), TelemetrySignalObservation> seen = [];

    /// <summary>Null when the log says nothing about the signal.</summary>
    public TelemetrySignalObservation? Find(string destinationId, TelemetrySignalKind signal) =>
        seen.GetValueOrDefault((destinationId, signal));

    public void Read(string line)
    {
        if (Count().Match(line) is { Success: true } count)
            ReadCount(count);
        else if (line.Split('\t', 5) is [_, _, _, var message, var fields])
            ReadMessage(message, fields);
    }

    private void ReadCount(Match count)
    {
        TelemetrySignalKind? signal = count.Groups["signal"].Value switch
        {
            "log_records" => TelemetrySignalKind.Logs,
            "metric_points" => TelemetrySignalKind.Metrics,
            "spans" => TelemetrySignalKind.Traces,
            _ => null,
        };
        if (signal is not { } known)
            return;
        var delivered = count.Groups["result"].Value == "sent";
        Add(count.Groups["id"].Value, known, new TelemetrySignalObservation(delivered, !delivered, false, null));
    }

    private void ReadMessage(string message, string fields)
    {
        var (lost, retried, partial) = message switch
        {
            "Exporting failed. Will retry the request after interval." => (false, true, false),
            "Exporting failed. Dropping data." or "Exporting failed. Rejecting data." => (true, false, false),
            // The collector counts all of the request as delivered.
            "Partial success response" => (true, false, true),
            _ => (false, false, false),
        };
        if (!lost && !retried)
            return;
        try
        {
            using var document = JsonDocument.Parse(fields);
            var error = Text("error") ?? "";
            // A destination can take everything and still send a warning.
            if (partial && Dropped(document.RootElement) == 0)
                return;
            // The request is still in the queue on the volume.
            if (error.StartsWith("interrupted due to shutdown", StringComparison.Ordinal))
                return;
            if (Component().Match(Text("otelcol.component.id") ?? "") is not { Success: true } component ||
                !Enum.TryParse<TelemetrySignalKind>(Text("otelcol.signal"), true, out var signal))
                return;
            Add(
                component.Groups["id"].Value,
                signal,
                new TelemetrySignalObservation(
                    false,
                    lost,
                    retried,
                    partial ? TelemetryDeliveryFailure.RequestRefused : Classify(error)));

            static long? Dropped(JsonElement fields)
            {
                foreach (var name in (string[])["dropped_log_records", "dropped_data_points", "dropped_spans"])
                    if (fields.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
                        value.TryGetInt64(out var dropped))
                        return dropped;
                return null;
            }

            string? Text(string name) =>
                document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
        }
        catch (JsonException)
        {
            // Kubernetes returns only a part of a line when the answer is too long.
        }
    }

    private void Add(
        string destinationId,
        TelemetrySignalKind signal,
        TelemetrySignalObservation added)
    {
        var current = Find(destinationId, signal) ?? new TelemetrySignalObservation(false, false, false, null);
        seen[(destinationId, signal)] = new TelemetrySignalObservation(
            current.Delivered || added.Delivered,
            current.Lost || added.Lost,
            current.Retried || added.Retried,
            added.Failure ?? current.Failure);
    }

    /// <returns>Null when the error does not say why the destination gets no data.</returns>
    internal static TelemetryDeliveryFailure? Classify(string error)
    {
        if (error.Contains("sending queue is full", StringComparison.Ordinal))
            return null;
        if (HttpStatus().Match(error) is { Success: true } http)
            return int.Parse(http.Groups[1].Value, CultureInfo.InvariantCulture) switch
            {
                401 or 403 => TelemetryDeliveryFailure.CredentialsRejected,
                429 => TelemetryDeliveryFailure.RateLimited,
                >= 500 => TelemetryDeliveryFailure.DestinationError,
                _ => TelemetryDeliveryFailure.RequestRefused,
            };
        if (GrpcStatus().Match(error) is { Success: true } grpc)
            return grpc.Groups[1].Value switch
            {
                "Unauthenticated" or "PermissionDenied" => TelemetryDeliveryFailure.CredentialsRejected,
                "ResourceExhausted" => TelemetryDeliveryFailure.RateLimited,
                "DeadlineExceeded" => TelemetryDeliveryFailure.NoAnswer,
                "InvalidArgument" or "Unimplemented" or "NotFound" or "FailedPrecondition" or "AlreadyExists"
                    or "OutOfRange" => TelemetryDeliveryFailure.RequestRefused,
                "Unavailable" when NoConnection().IsMatch(error) => ClassifyConnection(error),
                _ => TelemetryDeliveryFailure.DestinationError,
            };
        return error.Contains("failed to make an HTTP request", StringComparison.Ordinal) || error.Contains(
            "context deadline exceeded",
            StringComparison.Ordinal)
            ? ClassifyConnection(error)
            : TelemetryDeliveryFailure.Unknown;
    }

    private static TelemetryDeliveryFailure ClassifyConnection(string error)
    {
        if (error.Contains("x509: ", StringComparison.Ordinal) || error.Contains(
                "failed to verify certificate",
                StringComparison.Ordinal))
            return TelemetryDeliveryFailure.CertificateNotTrusted;
        return OtherProtocol().IsMatch(error)
            ? TelemetryDeliveryFailure.RequestRefused
            : TelemetryDeliveryFailure.NoAnswer;
    }

    // A line that begins with a part of another one has the text of a destination, and then more after a count.
    [GeneratedRegex(
        @"^otelcol_exporter_(?<result>sent|send_failed|enqueue_failed)_(?<signal>[a-z_]+)\{exporter=otlp_(?:http|grpc)/(?<id>[0-9a-f]{24})\} [0-9.e+]+$",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex Count();

    [GeneratedRegex(
        "^otlp_(?:http|grpc)/(?<id>[0-9a-f]{24})$",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex Component();

    [GeneratedRegex("responded with HTTP Status Code ([0-9]{3})", RegexOptions.CultureInvariant)]
    private static partial Regex HttpStatus();

    [GeneratedRegex("rpc error: code = ([A-Za-z]+)", RegexOptions.CultureInvariant)]
    private static partial Regex GrpcStatus();

    [GeneratedRegex(
        "code = Unavailable desc = (?:connection error|name resolver error|last connection error|dns:)",
        RegexOptions.CultureInvariant)]
    private static partial Regex NoConnection();

    /// <summary>Something answers, but not in the protocol of the destination.</summary>
    [GeneratedRegex(
        "server gave HTTP response to HTTPS client|does not look like a TLS handshake|malformed HTTP response|error reading server preface",
        RegexOptions.CultureInvariant)]
    private static partial Regex OtherProtocol();
}

/// <summary>What the receiver has dropped, by its log.</summary>
internal static partial class TelemetryDropLog
{
    public static DroppedTelemetry? Read(TelemetryLogLine line)
    {
        if (Count().Match(line.Text) is not { Success: true } match ||
            !Enum.TryParse<TelemetrySignalKind>(match.Groups["signal"].Value, true, out var signal) || !long.TryParse(
                match.Groups["count"].Value,
                CultureInfo.InvariantCulture,
                out var count) || count <= 0)
            return null;
        if (match.Groups["reason"].Value == "other_header")
            return new DroppedTelemetry(null, signal, count, line.AtUtc);

        var names = Id()
            .Matches(match.Groups["sender"].Value)
            .ToImmutableDictionary(id => id.Groups["name"].Value, id => id.Groups["id"].Value, StringComparer.Ordinal);
        return names.TryGetValue("tenant", out var tenant) && names.TryGetValue("resource", out var resource)
            ? new DroppedTelemetry(new TelemetrySender(tenant, resource), signal, count, line.AtUtc)
            : null;
    }

    [GeneratedRegex(
        @"^vpole\.(?<reason>missing_header|other_header)\.(?<signal>logs|metrics|traces)\{(?<sender>[a-z0-9_.,=]*)\} (?<count>[0-9]+)$",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex Count();

    [GeneratedRegex(
        @"(?<=^|,)vpole\.(?<name>tenant|resource)\.id=(?<id>[0-9a-f]{24})(?=,|$)",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex Id();
}
