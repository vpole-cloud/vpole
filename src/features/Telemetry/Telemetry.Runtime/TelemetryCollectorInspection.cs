// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using k8s;
using k8s.Autorest;
using k8s.Models;
using Microsoft.Extensions.Options;
using Pole.Features.Core.Kubernetes;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Telemetry.Contracts;

namespace Pole.Features.Telemetry.Runtime;

/// <summary>Tells an administrator what is missing in the installation of the collector.</summary>
public sealed class TelemetryCollectorInspection(
    LookupDefaultDeploymentTarget lookupTarget,
    IKubernetesClientProvider clients,
    IOptions<TelemetryExporterOptions> options,
    GetRuntimeCellNamespacePrefix namespacePrefix,
    TimeProvider time
)
{
    /// <summary>
    ///     The version in Chart.yaml. A test compares them. Raise both when vPole needs something that the old chart does not
    ///     have.
    /// </summary>
    internal const string ChartVersion = "0.3.0";

    internal const string ChartVersionKey = PoleMetadataKeys.Prefix + "telemetry-chart-version";
    internal const string NamespacePrefixKey = PoleMetadataKeys.Prefix + "telemetry-namespace-prefix";

    private static readonly TimeSpan LongestCheck = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan LongestNetworkWait = TimeSpan.FromMinutes(1);

    // A normal rollout takes about two minutes and is no problem. After this time the next one may start.
    private static readonly TimeSpan LongestRollout = TimeSpan.FromMinutes(5);

    /// <summary>The <see cref="InspectTelemetryCollector" /> contract.</summary>
    public async Task<TelemetryCollectorStatus> InspectAsync(CancellationToken ct)
    {
        var status = new TelemetryCollectorStatus(
            [],
            ChartVersion,
            null,
            namespacePrefix(),
            null,
            null,
            null,
            time.GetUtcNow().UtcDateTime);
        if ((await lookupTarget(ct)).Value is not DeploymentTargetLookupDto target)
            return status with { Problems = [TelemetryCollectorProblem.ClusterNotConfigured] };

        var problems = new List<TelemetryCollectorProblem>();
        if (!target.Enabled || target.DeletionRequested)
            problems.Add(TelemetryCollectorProblem.ClusterDisabled);
        var collector
            = target.WorkloadConfiguration.NetworkSources.Get(TelemetryExporterReconciler.CollectorSourceName) as
                DeploymentTargetPodNetworkSourceDto;
        if (collector is null)
            problems.Add(TelemetryCollectorProblem.NetworkSourceMissing);
        if (target.WorkloadConfiguration.NetworkDestinations.TelemetryReceiverHost() is null)
            problems.Add(TelemetryCollectorProblem.NetworkDestinationMissing);
        if (target.NetworkPolicy.Readiness != NetworkPolicyReadiness.EnforcementAttested)
            problems.Add(TelemetryCollectorProblem.NetworkPolicyNotEnforced);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(LongestCheck);
        try
        {
            var client = await clients.GetAsync(target.Id, limit.Token);
            if (collector is not null)
                status = await InspectChartAsync(client, collector.Namespace, status, problems, limit.Token);
            status = status with { Exporter = await InspectExporterAsync(client, problems, limit.Token) };
        }
        catch (Exception exception) when (exception is HttpOperationException or KubernetesException
                                              or HttpRequestException or DeploymentTargetUnavailableException ||
                                          (exception is OperationCanceledException && !ct.IsCancellationRequested))
        {
            problems.Add(TelemetryCollectorProblem.ClusterUnavailable);
        }

        return status with { Problems = [.. problems.Order()] };
    }

    private async Task<TelemetryCollectorStatus> InspectChartAsync(
        IKubernetes client,
        string namespaceName,
        TelemetryCollectorStatus status,
        List<TelemetryCollectorProblem> problems,
        CancellationToken ct)
    {
        if (await TelemetryCollectorChart.FindAsync(client, namespaceName, ct) is not var (agent, receiver))
        {
            problems.Add(TelemetryCollectorProblem.ChartNotInstalled);
            return status;
        }

        var version = agent.GetAnnotation(ChartVersionKey);
        if (version != ChartVersion)
            problems.Add(TelemetryCollectorProblem.ChartVersionDiffers);
        if (agent.GetAnnotation(NamespacePrefixKey) != namespacePrefix())
            problems.Add(TelemetryCollectorProblem.NamespacePrefixDiffers);
        var cluster = new TelemetryExporterCluster(client, options.Value.ToSettings());
        if (!await cluster.HasCertificateAsync(namespaceName, TelemetryExporterReconciler.AgentTlsSecretName, ct) ||
            !await cluster.HasCertificateAsync(namespaceName, TelemetryExporterReconciler.ReceiverTlsSecretName, ct))
            problems.Add(TelemetryCollectorProblem.CertificatesMissing);

        var agents = new TelemetryCollectorPods(
            agent.Status?.DesiredNumberScheduled ?? 0,
            agent.Status?.NumberReady ?? 0);
        var receivers = new TelemetryCollectorPods(receiver.Spec.Replicas ?? 1, receiver.Status?.ReadyReplicas ?? 0);
        if (agents.Wanted == 0 || agents.Ready < agents.Wanted)
            problems.Add(TelemetryCollectorProblem.AgentNotReady);
        if (receivers.Ready < receivers.Wanted)
            problems.Add(TelemetryCollectorProblem.ReceiverNotReady);
        return status with { ChartVersion = version, Agent = agents, Receiver = receivers };
    }

    private async Task<TelemetryExporterStatus?> InspectExporterAsync(
        IKubernetes client,
        List<TelemetryCollectorProblem> problems,
        CancellationToken ct)
    {
        var cluster = new TelemetryExporterCluster(client, options.Value.ToSettings());
        V1StatefulSet? statefulSet;
        TelemetryExporterState state;
        try
        {
            statefulSet = await cluster.ReadStatefulSetAsync(ct);
            state = (await cluster.ReadStateAsync(ct)).State;
        }
        catch (TelemetryExporterOwnershipException)
        {
            statefulSet = null;
            state = TelemetryExporterState.Initial;
        }

        var pods = new TelemetryCollectorPods(
            TelemetryExporterManifest.Replicas,
            statefulSet?.Spec.Replicas > 0 ? statefulSet.Status?.ReadyReplicas ?? 0 : 0);
        if (state.Content is null)
            problems.Add(TelemetryCollectorProblem.ExporterNotStarted);
        else if (statefulSet is not null && (await cluster.ListPodsAsync(ct)).Any(WaitsForNetwork))
            problems.Add(TelemetryCollectorProblem.ExporterNetworkOpen);
        else if (pods.Ready < pods.Wanted || (!state.Ready && state.StartedAt + LongestRollout <= time.GetUtcNow()))
            problems.Add(TelemetryCollectorProblem.ExporterNotReady);
        if (state.Rejected.Count > 0)
            problems.Add(TelemetryCollectorProblem.DestinationsLeftOut);
        return statefulSet is null
            ? null
            : new TelemetryExporterStatus(
                pods,
                state.Applied.Count,
                [
                    .. state.Rejected
                        .Values
                        .GroupBy(problem => problem)
                        .OrderBy(group => group.Key)
                        .Select(group => new TelemetryDestinationsLeftOut(group.Key, group.Count())),
                ]);
    }

    private bool WaitsForNetwork(V1Pod pod) => pod.Status?.InitContainerStatuses?.Any(status =>
        status.Name == TelemetryExporterManifest.NetworkContainer &&
        status.State?.Running?.StartedAt + LongestNetworkWait <= time.GetUtcNow().UtcDateTime) == true;
}
