// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Pole.Features.Telemetry.Contracts;

namespace Pole.Features.Telemetry.Runtime;

/// <param name="Revision">Revision of the destination in vPole.</param>
/// <param name="Fingerprint">See <see cref="TelemetryExporterEntry.Fingerprint" />.</param>
internal sealed record AppliedTelemetryDestination(
    long Revision,
    string Fingerprint
);

/// <param name="Fingerprint">The settings that are left out. Other settings of the destination get a new chance.</param>
/// <param name="Confirmed">False when the destination is only one of several that may have stopped the exporter.</param>
internal sealed record LeftOutTelemetryDestination(
    string Fingerprint,
    bool Confirmed
);

/// <summary>
///     What the reconciler remembers between its turns. It depends on credentials, so it is stored in a Secret next to
///     them. The Secret also decides which server may write the next revision.
/// </summary>
/// <param name="Revision">The last revision that was started.</param>
/// <param name="Content">Identifies the content of the revision. Null when the exporter is stopped.</param>
/// <param name="StartedAt">When the revision was started.</param>
/// <param name="Ready">All pods have run with the revision.</param>
/// <param name="RevokedAt">Since when a pod of an older revision may know a credential that was revoked.</param>
/// <param name="Applied">The destinations of the revision.</param>
/// <param name="Proven">Fingerprints of the last revision that became ready.</param>
/// <param name="LeftOut">Destinations with settings that stopped the exporter.</param>
/// <param name="Rejected">Every destination that the revision does not contain, with the reason.</param>
/// <param name="RetestAt">When the next destination that is not confirmed gets another chance.</param>
internal sealed record TelemetryExporterState(
    long Revision,
    string? Content,
    DateTimeOffset StartedAt,
    bool Ready,
    DateTimeOffset? RevokedAt,
    ImmutableSortedDictionary<string, AppliedTelemetryDestination> Applied,
    ImmutableSortedDictionary<string, string> Proven,
    ImmutableSortedDictionary<string, LeftOutTelemetryDestination> LeftOut,
    ImmutableSortedDictionary<string, TelemetryDestinationProblem> Rejected,
    DateTimeOffset RetestAt
)
{
    private static readonly TimeSpan BetweenRetests = TimeSpan.FromMinutes(10);

    public static TelemetryExporterState Initial { get; } = new(
        0,
        null,
        DateTimeOffset.UnixEpoch,
        false,
        null,
        ImmutableSortedDictionary<string, AppliedTelemetryDestination>.Empty,
        ImmutableSortedDictionary<string, string>.Empty,
        ImmutableSortedDictionary<string, LeftOutTelemetryDestination>.Empty,
        ImmutableSortedDictionary<string, TelemetryDestinationProblem>.Empty,
        DateTimeOffset.UnixEpoch);

    public TelemetryExporterState Start(
        string content,
        ImmutableSortedDictionary<string, AppliedTelemetryDestination> applied,
        bool revoked,
        DateTimeOffset now) => this with
    {
        Revision = checked(Revision + 1),
        Content = content,
        StartedAt = now,
        Ready = false,
        RevokedAt = RevokedAt ?? (revoked ? now : null),
        Applied = applied,
    };

    public TelemetryExporterState Stop() => this with
    {
        Content = null,
        Ready = false,
        RevokedAt = null,
        Applied = Initial.Applied,
        Rejected = Initial.Rejected,
    };

    public TelemetryExporterState BecomeReady() => this with
    {
        Ready = true,
        RevokedAt = null,
        Proven = Applied.ToImmutableSortedDictionary(item => item.Key, item => item.Value.Fingerprint),
    };

    /// <summary>
    ///     Leaves out what stopped the exporter. Only destinations with settings that have never worked can be the reason.
    ///     The message can contain text of a tenant, so it cannot accuse any other destination.
    /// </summary>
    /// <param name="message">The last output of a pod that does not start.</param>
    /// <param name="now">The current time.</param>
    /// <returns>The same instance when the settings of tenants are not the reason.</returns>
    public TelemetryExporterState Break(string message, DateTimeOffset now)
    {
        var suspects = Applied
            .Where(item => !Proven.TryGetValue(item.Key, out var proven) || proven != item.Value.Fingerprint)
            .ToArray();
        if (suspects.Length == 0)
            return this;
        var named = TelemetryExporterLog.DestinationIds(message).ToHashSet(StringComparer.Ordinal);
        var guilty = suspects.Where(item => named.Contains(item.Key)).ToArray();
        var confirmed = guilty.Length > 0 || suspects.Length == 1;
        return this with
        {
            LeftOut = LeftOut.SetItems(
                (guilty.Length > 0 ? guilty : suspects).Select(item => KeyValuePair.Create(
                    item.Key,
                    new LeftOutTelemetryDestination(item.Value.Fingerprint, confirmed)))),
            RetestAt = now + BetweenRetests,
        };
    }

    /// <summary>Gives one destination that is not confirmed another chance. If it is the reason, it is then the only one.</summary>
    public TelemetryExporterState Retest(DateTimeOffset now) =>
        Ready && RetestAt <= now && LeftOut.FirstOrDefault(item => !item.Value.Confirmed).Key is { } destination
            ? this with { LeftOut = LeftOut.Remove(destination), RetestAt = now + BetweenRetests }
            : this;
}

internal static partial class TelemetryExporterLog
{
    /// <summary>
    ///     Destinations that the collector names in the error with which it ends, as an exporter or by the file of a queue.
    ///     The lines before it also name destinations that only started or stopped. Nothing else of the text may be used:
    ///     it can contain credentials.
    /// </summary>
    public static IEnumerable<string> DestinationIds(string message)
    {
        var start = ("\n" + message).LastIndexOf("\nError: ", StringComparison.Ordinal);
        return start < 0
            ? []
            : Exporter()
                .Matches(message, start)
                .Select(match => match.Groups[1].Value)
                .Distinct(StringComparer.Ordinal);
    }

    [GeneratedRegex("otlp_(?:http|grpc)[/_]([0-9a-f]{24})", RegexOptions.CultureInvariant)]
    private static partial Regex Exporter();
}
