// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using k8s;
using k8s.Models;

namespace Pole.Features.Telemetry.Runtime;

/// <summary>
///     The parts of the collector chart in the cluster. Its labels name it, because the administrator chooses the name of
///     the release.
/// </summary>
internal sealed record TelemetryCollectorChart(
    V1DaemonSet Agent,
    V1Deployment Receiver
)
{
    private const string Selector = "app.kubernetes.io/name=vpole-telemetry";

    /// <returns>
    ///     Null only when the cluster has answered that a part does not exist. An error is not such an answer: it must not
    ///     stop a running exporter.
    /// </returns>
    public static async Task<TelemetryCollectorChart?> FindAsync(
        IKubernetes client,
        string namespaceName,
        CancellationToken ct)
    {
        var agents = await client.AppsV1.ListNamespacedDaemonSetAsync(
            namespaceName,
            labelSelector: Selector,
            cancellationToken: ct);
        var receivers = await client.AppsV1.ListNamespacedDeploymentAsync(
            namespaceName,
            labelSelector: Selector,
            cancellationToken: ct);
        return agents.Items.FirstOrDefault() is { } agent && receivers.Items.FirstOrDefault() is { } receiver
            ? new TelemetryCollectorChart(agent, receiver)
            : null;
    }
}
