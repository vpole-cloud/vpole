// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;

namespace Pole.Features.Telemetry.Contracts;

/// <summary>What an administrator has to do before telemetry is delivered, in the order of the installation.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TelemetryCollectorProblem>))]
public enum TelemetryCollectorProblem
{
    /// <summary>vPole runs without a cluster. The exporter starts when one is connected.</summary>
    ClusterNotConfigured,

    /// <summary>The cluster is disabled or is being removed, so the exporter is stopped.</summary>
    ClusterDisabled,

    /// <summary>The cluster settings have no network source for the collector.</summary>
    NetworkSourceMissing,

    /// <summary>
    ///     The cluster settings have no pod destination for the receiver, so user applications cannot send OTLP. Logs and
    ///     managed metrics arrive without it.
    /// </summary>
    NetworkDestinationMissing,

    /// <summary>Nobody has attested that the cluster enforces NetworkPolicies, so vPole does not start the exporter.</summary>
    NetworkPolicyNotEnforced,

    /// <summary>The cluster does not answer, or vPole may not read the collector.</summary>
    ClusterUnavailable,

    ChartNotInstalled,
    ChartVersionDiffers,

    /// <summary>The agent looks for logs of another installation.</summary>
    NamespacePrefixDiffers,

    /// <summary>vPole has not written the client certificates yet, or Secrets of somebody else have their names.</summary>
    CertificatesMissing,

    AgentNotReady,
    ReceiverNotReady,

    /// <summary>vPole starts the exporter by itself, up to five minutes after the installation is complete.</summary>
    ExporterNotStarted,

    /// <summary>A pod of the exporter waits for more than a minute until its network policy is in effect.</summary>
    ExporterNetworkOpen,

    ExporterNotReady,
    DestinationsLeftOut,
}

[JsonConverter(typeof(JsonStringEnumConverter<TelemetryDestinationProblem>))]
public enum TelemetryDestinationProblem
{
    /// <summary>A value is not printable ASCII, for example because it ends with a line break.</summary>
    HeaderValue,

    HeadersTooLarge,

    CertificateAuthority,

    /// <summary>The credentials cannot be decrypted, and the exporter has no settings to keep.</summary>
    CredentialsUnavailable,

    /// <summary>The exporter did not start with these settings.</summary>
    StopsExporter,

    /// <summary>The volume has no room for the queues of one more destination.</summary>
    NoCapacity,
}

public sealed record TelemetryCollectorPods(
    int Wanted,
    int Ready
);

public sealed record TelemetryDestinationsLeftOut(
    TelemetryDestinationProblem Problem,
    int Destinations
);

/// <param name="Pods">Pods of the exporter.</param>
/// <param name="Destinations">Destinations of all tenants that the exporter sends data to.</param>
/// <param name="LeftOut">Destinations that get no data, without their names: those belong to the tenants.</param>
public sealed record TelemetryExporterStatus(
    TelemetryCollectorPods Pods,
    int Destinations,
    IReadOnlyList<TelemetryDestinationsLeftOut> LeftOut
);

/// <param name="Problems">Empty when telemetry is delivered.</param>
/// <param name="ExpectedChartVersion">The version of the collector chart that belongs to this vPole.</param>
/// <param name="ChartVersion">The installed version, or null.</param>
/// <param name="ExpectedNamespacePrefix">The value that the chart needs as <c>namespacePrefix</c>.</param>
/// <param name="Agent">Pods that read logs and metrics, one on each node.</param>
/// <param name="Receiver">Pods that take OTLP from workloads.</param>
/// <param name="Exporter">Null when vPole has not started it.</param>
/// <param name="CheckedAtUtc">When the cluster was asked.</param>
/// <param name="DroppedWithOtherHeader">
///     OTLP of all tenants with a header that belongs to another pod. Null when nothing was dropped in the last hour.
/// </param>
public sealed record TelemetryCollectorStatus(
    IReadOnlyList<TelemetryCollectorProblem> Problems,
    string ExpectedChartVersion,
    string? ChartVersion,
    string ExpectedNamespacePrefix,
    TelemetryCollectorPods? Agent,
    TelemetryCollectorPods? Receiver,
    TelemetryExporterStatus? Exporter,
    DateTime CheckedAtUtc,
    TelemetryDropCounts? DroppedWithOtherHeader = null
);

/// <summary>OTLP that the receiver dropped, by signal. A signal is null when nothing was dropped in the last hour.</summary>
public sealed record TelemetryDropCounts(
    TelemetryDropCount? Logs,
    TelemetryDropCount? Metrics,
    TelemetryDropCount? Traces
);

/// <param name="Count">Log records, data points or spans.</param>
/// <param name="SinceUtc">The first of them.</param>
/// <param name="LastAtUtc">The last of them.</param>
public sealed record TelemetryDropCount(
    long Count,
    DateTime SinceUtc,
    DateTime LastAtUtc
);

public delegate Task<TelemetryCollectorStatus> InspectTelemetryCollector(CancellationToken cancellationToken = default);
