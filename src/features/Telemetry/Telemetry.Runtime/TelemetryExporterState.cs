// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Pole.Features.Telemetry.Contracts;

namespace Pole.Features.Telemetry.Runtime;

/// <param name="Revision">Revision of the destination in vPole.</param>
/// <param name="Fingerprint">See <see cref="TelemetryExporterEntry.Fingerprint" />.</param>
/// <param name="Signals">The signals that somebody sends to the destination.</param>
/// <param name="SettingsSince">
///     The first revision of the exporter with this fingerprint. Unlike the fingerprint it says nothing about the
///     credentials, so it can leave the Secret.
/// </param>
internal sealed record AppliedTelemetryDestination(
    long Revision,
    string Fingerprint,
    TelemetryDestinationSignals Signals,
    long SettingsSince = 0
);

/// <summary>The signals that the exporter sends to a destination.</summary>
public sealed record TelemetryDestinationSignals(
    bool Logs,
    bool Metrics,
    bool Traces
);

/// <param name="Fingerprint">The settings that are left out. Other settings of the destination get a new chance.</param>
/// <param name="Confirmed">
///     True when the collector has named the destination, or when it failed again as the only new one. Others are tested
///     again.
/// </param>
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
/// <param name="Revoked">A pod of an older revision may know credentials that it must not use any more.</param>
/// <param name="Applied">The destinations of the revision.</param>
/// <param name="Exposed">The destinations of every revision that a pod may still run.</param>
/// <param name="Proven">Fingerprints of the last revision that became ready.</param>
/// <param name="LeftOut">Destinations with settings that stopped the exporter.</param>
/// <param name="Rejected">Every destination that the revision does not contain, with the reason.</param>
/// <param name="Denied">Destinations that may not use their credentials any more.</param>
/// <param name="RetestAt">When the next destination that is not confirmed gets another chance.</param>
/// <param name="Retested">The destination that has its second chance now.</param>
/// <param name="Unexplained">The revision does not start, and no destination is the reason.</param>
internal sealed record TelemetryExporterState(
    long Revision,
    string? Content,
    DateTimeOffset StartedAt,
    bool Ready,
    bool Revoked,
    ImmutableSortedDictionary<string, AppliedTelemetryDestination> Applied,
    ImmutableSortedSet<string> Exposed,
    ImmutableSortedDictionary<string, string> Proven,
    ImmutableSortedDictionary<string, LeftOutTelemetryDestination> LeftOut,
    ImmutableSortedDictionary<string, TelemetryDestinationProblem> Rejected,
    ImmutableSortedSet<string> Denied,
    DateTimeOffset RetestAt,
    string? Retested,
    bool Unexplained
)
{
    private static readonly TimeSpan BetweenRetests = TimeSpan.FromMinutes(10);

    public static TelemetryExporterState Initial { get; } = new(
        0,
        null,
        DateTimeOffset.UnixEpoch,
        false,
        false,
        ImmutableSortedDictionary<string, AppliedTelemetryDestination>.Empty,
        ImmutableSortedSet<string>.Empty,
        ImmutableSortedDictionary<string, string>.Empty,
        ImmutableSortedDictionary<string, LeftOutTelemetryDestination>.Empty,
        ImmutableSortedDictionary<string, TelemetryDestinationProblem>.Empty,
        ImmutableSortedSet<string>.Empty,
        DateTimeOffset.UnixEpoch,
        null,
        false);

    public TelemetryExporterState Start(
        string content,
        ImmutableSortedDictionary<string, AppliedTelemetryDestination> applied,
        DateTimeOffset now) => this with
    {
        Revision = checked(Revision + 1),
        Content = content,
        StartedAt = now,
        Ready = false,
        Applied = applied.ToImmutableSortedDictionary(
            item => item.Key,
            item => item.Value with
            {
                SettingsSince = Applied.TryGetValue(item.Key, out var current) &&
                current.Fingerprint == item.Value.Fingerprint
                    ? current.SettingsSince
                    : checked(Revision + 1),
            }),
        Exposed = Exposed.Union(applied.Keys),
        Unexplained = false,
    };

    /// <summary>
    ///     Notes when a pod may still know the credentials of a destination that is gone or lost its access. The last
    ///     revision does not have to contain it: a pod of an older one can still run.
    /// </summary>
    /// <param name="destinations">All destinations that may have credentials in the exporter.</param>
    public TelemetryExporterState Revoke(IEnumerable<string> destinations) =>
        !Revoked && Exposed.Except(destinations).Count > 0 ? this with { Revoked = true } : this;

    public TelemetryExporterState Stop() => this with
    {
        Content = null,
        Ready = false,
        Revoked = false,
        Applied = Initial.Applied,
        Exposed = Initial.Exposed,
        Rejected = Initial.Rejected,
        Denied = Initial.Denied,
    };

    public TelemetryExporterState BecomeReady() => this with
    {
        Ready = true,
        Revoked = false,
        Exposed = [.. Applied.Keys],
        Retested = null,
        Unexplained = false,
        Proven = Applied.ToImmutableSortedDictionary(item => item.Key, item => item.Value.Fingerprint),
    };

    /// <summary>
    ///     Leaves out what stopped the exporter. Only destinations with settings that have never worked can be the reason.
    ///     The message can contain text of a tenant, so it cannot accuse any other destination.
    /// </summary>
    /// <param name="message">The last output of a pod that does not start.</param>
    /// <param name="now">The current time.</param>
    /// <returns>Without another destination left out when the settings of tenants are not the reason.</returns>
    public TelemetryExporterState Break(string message, DateTimeOffset now)
    {
        var suspects = Applied
            .Where(item => !Proven.TryGetValue(item.Key, out var proven) || proven != item.Value.Fingerprint)
            .ToArray();
        if (suspects.Length == 0)
            return Unexplained ? this : this with { Unexplained = true };
        var named = TelemetryExporterLog.DestinationIds(message).ToHashSet(StringComparer.Ordinal);
        var guilty = suspects.Where(item => named.Contains(item.Key)).ToArray();
        // A single suspect may be innocent too, for example when a node or a volume is the reason.
        var confirmed = guilty.Length > 0 || (suspects.Length == 1 && suspects[0].Key == Retested);
        return this with
        {
            LeftOut = LeftOut.SetItems(
                (guilty.Length > 0 ? guilty : suspects).Select(item => KeyValuePair.Create(
                    item.Key,
                    new LeftOutTelemetryDestination(item.Value.Fingerprint, confirmed)))),
            RetestAt = now + BetweenRetests,
            Retested = null,
        };
    }

    /// <summary>Gives one destination that is not confirmed another chance, alone. If it fails again, it is the reason.</summary>
    public TelemetryExporterState Retest(DateTimeOffset now) => Ready && RetestAt <= now &&
        LeftOut.FirstOrDefault(item => !item.Value.Confirmed).Key is { } destination
            ? this with
            {
                LeftOut = LeftOut.Remove(destination), RetestAt = now + BetweenRetests, Retested = destination,
            }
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
