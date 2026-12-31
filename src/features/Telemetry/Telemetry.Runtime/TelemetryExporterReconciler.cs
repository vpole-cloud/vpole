// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using k8s;
using k8s.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Telemetry.Contracts;

namespace Pole.Features.Telemetry.Runtime;

/// <summary>Keeps the exporter in the cluster equal to the current routes of all tenants.</summary>
public sealed class TelemetryExporterReconciler(
    LookupDefaultDeploymentTarget lookupTarget,
    IKubernetesClientProvider clients,
    LoadTelemetryRoutes loadRoutes,
    IOptions<TelemetryExporterOptions> options,
    TimeProvider time,
    ILogger<TelemetryExporterReconciler> logger
)
{
    /// <summary>The network source that names the agent. It can also be a Prometheus of the operator.</summary>
    internal const string CollectorSourceName = "telemetry/collector";

    internal const string AgentTlsSecretName = "vpole-telemetry-agent-tls";
    internal const string ReceiverTlsSecretName = "vpole-telemetry-receiver-tls";

    // A pod starts in seconds. The time covers pulling the image. It counts for each pod, because the second one of a
    // rollout starts about a minute after the first.
    private static readonly TimeSpan BrokenAfter = TimeSpan.FromMinutes(2);
    private const int BrokenRestarts = 2;
    private static readonly TimeSpan RevokedValueLimit = TimeSpan.FromMinutes(5);

    public async Task<TelemetryExporterPassResult> RunAsync(TelemetryExporterPass pass, CancellationToken ct)
    {
        if ((await lookupTarget(ct)).Value is not DeploymentTargetLookupDto target)
            return new TelemetryExporterPassResult(false, true);

        var collector
            = target.WorkloadConfiguration.NetworkSources.Get(CollectorSourceName) as
                DeploymentTargetPodNetworkSourceDto;
        if (collector is null || !target.Enabled || target.DeletionRequested ||
            target.NetworkPolicy.Readiness != NetworkPolicyReadiness.EnforcementAttested)
        {
            await StopAsync(await clients.GetForCleanupAsync(target.Id, ct), ct);
            return new TelemetryExporterPassResult(false, true);
        }

        var client = await clients.GetAsync(target.Id, ct);
        if (await TelemetryCollectorChart.FindAsync(client, collector.Namespace, ct) is null)
        {
            // Nothing sends to the exporter, and the namespace can belong to a Prometheus of the operator.
            await StopAsync(client, ct);
            return new TelemetryExporterPassResult(false, true);
        }

        return await RunAsync(client, target, collector.Namespace, pass, ct);
    }

    /// <summary>
    ///     Without the network policies a tenant could reach every address of the cluster through the exporter. The queues
    ///     stay on their volumes, the credentials do not.
    /// </summary>
    private async Task StopAsync(IKubernetes client, CancellationToken ct)
    {
        var cluster = new TelemetryExporterCluster(client, options.Value.ToSettings());
        if (!await cluster.ExistsAsync(ct))
            return;
        if (await cluster.ReadStatefulSetAsync(ct) is { } statefulSet)
            await cluster.StopPodsAsync(statefulSet, ct);
        var stored = await cluster.ReadStateAsync(ct);
        if (stored.State.Content is not null)
        {
            await cluster.WriteStateAsync(stored, stored.State.Stop(), ct);
            logger.LogWarning(
                "The telemetry exporter is stopped: the cluster settings have no network source {Source}, NetworkPolicy enforcement is not attested, or the collector chart is not installed.",
                CollectorSourceName);
        }

        await cluster.DeleteConfigurationBeforeAsync(long.MaxValue, ct);
    }

    private async Task<TelemetryExporterPassResult> RunAsync(
        IKubernetes client,
        DeploymentTargetLookupDto target,
        string collectorNamespace,
        TelemetryExporterPass pass,
        CancellationToken ct)
    {
        var settings = options.Value.ToSettings();
        var cluster = new TelemetryExporterCluster(client, settings);
        await cluster.EnsureNamespaceAsync(ct);
        // Before any pod can start.
        await cluster.EnsureNetworkPolicyAsync(
            TelemetryExporterNetworkPolicy.Build(
                settings,
                collectorNamespace,
                target.WorkloadConfiguration.NetworkDestinations),
            ct);
        await EnsureCertificatesAsync(cluster, settings, collectorNamespace, ct);

        var statefulSet = await cluster.ReadStatefulSetAsync(ct);
        var stored = await cluster.ReadStateAsync(ct);
        // Somebody has deleted the state. Another revision with a used number would find the Secrets of the old one.
        if (stored.State.Revision == 0 && statefulSet is not null)
            stored = stored with { State = stored.State with { Revision = Revision(statefulSet) } };
        var observed = await ObserveAsync(cluster, stored.State, statefulSet, ct);
        var broken = !observed.LeftOut.Equals(stored.State.LeftOut);
        if (observed != stored.State)
            stored = await cluster.WriteStateAsync(stored, observed, ct);
        // After a revocation also here: the turn that started the revision may have ended before it deleted anything.
        if (stored.State.Ready || stored.State.Revoked)
            await cluster.DeleteConfigurationBeforeAsync(stored.State.Revision, ct);

        if (!pass.MayReplaceConfiguration && !broken)
            return new TelemetryExporterPassResult(false, stored.State.Ready);
        return await ApplyAsync(cluster, settings, stored, statefulSet, ct);
    }

    private async Task EnsureCertificatesAsync(
        TelemetryExporterCluster cluster,
        TelemetryExporterSettings settings,
        string collectorNamespace,
        CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var authority = await cluster.EnsureAuthorityAsync(now, ct);
        if (!await cluster.EnsureCertificateAsync(
                settings.Namespace,
                TelemetryExporterManifest.TlsSecretName,
                authority,
                TelemetryExporterManifest.ServerNames(settings),
                now,
                ct))
            throw new TelemetryExporterOwnershipException("Secret", TelemetryExporterManifest.TlsSecretName);
        foreach (var name in (string[])[AgentTlsSecretName, ReceiverTlsSecretName])
            if (!await cluster.EnsureCertificateAsync(collectorNamespace, name, authority, [], now, ct))
                logger.LogWarning(
                    "The certificate {Secret} was not written: the namespace {Namespace} does not exist, or the Secret there belongs to somebody else.",
                    name,
                    collectorNamespace);
    }

    private async Task<TelemetryExporterState> ObserveAsync(
        TelemetryExporterCluster cluster,
        TelemetryExporterState state,
        V1StatefulSet? statefulSet,
        CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (state.Content is null || statefulSet is null || !HasRevision(statefulSet, state.Revision))
            return state;
        if (IsRolledOut(statefulSet))
            return state is { Ready: true, Revoked: false } ? state : state.BecomeReady();
        // A pod that restarts later, for example on another node, does not make the revision a new one.
        if (state.Ready)
            return state;

        // The new pods do not start or a node does not answer, and an old pod still sends with the revoked value.
        if (state.Revoked && state.StartedAt + RevokedValueLimit <= now)
            await cluster.DeletePodsOfOtherRevisionsAsync(statefulSet, ct);

        if (state.StartedAt + BrokenAfter > now)
            return state;
        var failure = (await cluster.ListPodsAsync(ct))
            .Where(pod => TelemetryExporterCluster.IsUpdated(pod, statefulSet) &&
                pod.Metadata.CreationTimestamp + BrokenAfter <= now.UtcDateTime)
            .Select(Failure)
            .FirstOrDefault(message => message is not null);
        if (failure is null)
            return state;
        var next = state.Break(failure, now);
        if (next.LeftOut.Equals(state.LeftOut))
        {
            if (next != state)
                logger.LogError(
                    "Revision {Revision} of the telemetry exporter does not start, and no destination is the reason.",
                    state.Revision);
        }
        else
            // The message can contain credentials and stays out of the log.
            logger.LogWarning(
                "Revision {Revision} of the telemetry exporter does not start. Left out: {Destinations}.",
                state.Revision,
                string.Join(", ", next.LeftOut.Keys));

        return next;
    }

    private async Task<TelemetryExporterPassResult> ApplyAsync(
        TelemetryExporterCluster cluster,
        TelemetryExporterSettings settings,
        StoredTelemetryExporterState stored,
        V1StatefulSet? statefulSet,
        CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var state = stored.State.Retest(now);
        var routes = await loadRoutes(ct);
        var destinations = new List<TelemetryExporterDestination>();
        var revisions = new Dictionary<string, long>(StringComparer.Ordinal);
        var denied = new List<string>();
        foreach (var route in routes.Destinations)
        {
            var id = route.Destination.DestinationId;
            TelemetryDestinationCredentials? credentials;
            switch (route.Credentials)
            {
                case TelemetryDestinationCredentials readable:
                    credentials = readable;
                    break;
                case TelemetryDestinationCredentialsUnavailable:
                    credentials = null;
                    break;
                default:
                    // Denied. Its queue goes too: whatever waits there was meant for access that no longer exists.
                    denied.Add(id);
                    continue;
            }

            revisions.Add(id, route.Destination.Revision);
            destinations.Add(
                new TelemetryExporterDestination(
                    id,
                    route.Destination.Connection switch
                    {
                        ExternalTelemetryConnection external => external,
                    },
                    credentials,
                    new TelemetryExporterResources(
                        route.LogResourceIds,
                        route.MetricResourceIds,
                        route.TraceResourceIds),
                    new TelemetryExporterGroups(
                        route.TenantId,
                        route.LogGroupIds,
                        route.MetricGroupIds,
                        route.TraceGroupIds),
                    route.InUse));
        }

        state = state.Revoke(revisions.Keys);
        var storage = StorageBytes(statefulSet, settings);
        var configuration = TelemetryExporterConfiguration.Create(
            destinations,
            routes.OwnChoiceResourceIds,
            storage,
            await HistoryAsync(cluster, state, destinations, revisions, ct));
        state = state with
        {
            LeftOut = state.LeftOut.RemoveRange(
                state.LeftOut.Keys.Except(
                    configuration.Rejected
                        .Where(item => item.Problem == TelemetryDestinationProblem.StopsExporter)
                        .Select(item => item.DestinationId))),
        };
        if (!configuration.Rejected
                .Select(item => KeyValuePair.Create(item.DestinationId, item.Problem))
                .SequenceEqual(state.Rejected))
            state = state with
            {
                Rejected = configuration.Rejected.ToImmutableSortedDictionary(
                    item => item.DestinationId,
                    item => item.Problem,
                    StringComparer.Ordinal),
            };
        if (!state.Denied.SetEquals(denied))
            state = state with { Denied = denied.ToImmutableSortedSet(StringComparer.Ordinal) };
        var content = Content(settings, configuration);
        await cluster.EnsureServiceAsync(ct);
        if (state.Content == content)
        {
            if (state != stored.State)
                await cluster.WriteStateAsync(stored, state, ct);
            if (state.Revoked)
                await cluster.DeleteConfigurationBeforeAsync(state.Revision, ct);
            await RepairAsync(cluster, settings, state, configuration, statefulSet, ct);
            return new TelemetryExporterPassResult(false, state.Ready);
        }

        var signals = destinations.ToDictionary(
            destination => destination.DestinationId,
            destination => new TelemetryDestinationSignals(
                destination.SendsLogs,
                destination.SendsMetrics,
                destination.SendsTraces),
            StringComparer.Ordinal);
        state = state.Start(
            content,
            configuration.Entries.ToImmutableSortedDictionary(
                entry => entry.Key,
                entry => new AppliedTelemetryDestination(
                    revisions[entry.Key],
                    entry.Value.Fingerprint(),
                    signals[entry.Key])),
            now);
        // First of all: the write fails when another server has started a revision.
        await cluster.WriteStateAsync(stored, state, ct);
        await cluster.CreateConfigurationAsync(
            TelemetryExporterManifest.BuildConfiguration(settings, state.Revision, configuration),
            ct);
        await cluster.WriteStatefulSetAsync(
            TelemetryExporterManifest.BuildStatefulSet(settings, state.Revision, configuration),
            statefulSet,
            ct);
        // A pod of the old revision that restarts now cannot read its configuration. It waits until it is replaced.
        if (state.Revoked)
            await cluster.DeleteConfigurationBeforeAsync(state.Revision, ct);
        logger.LogInformation(
            "Revision {Revision} of the telemetry exporter is starting with {Destinations} destinations, {Rejected} left out.",
            state.Revision,
            configuration.Entries.Count,
            configuration.Rejected.Count);
        return new TelemetryExporterPassResult(true, false);
    }

    /// <summary>What an interrupted turn or somebody else has left incomplete.</summary>
    private static async Task RepairAsync(
        TelemetryExporterCluster cluster,
        TelemetryExporterSettings settings,
        TelemetryExporterState state,
        TelemetryExporterConfiguration configuration,
        V1StatefulSet? statefulSet,
        CancellationToken ct)
    {
        await cluster.CreateConfigurationAsync(
            TelemetryExporterManifest.BuildConfiguration(settings, state.Revision, configuration),
            ct);
        if (statefulSet is null || !HasRevision(statefulSet, state.Revision) ||
            statefulSet.Spec.Replicas != TelemetryExporterManifest.Replicas)
            await cluster.WriteStatefulSetAsync(
                TelemetryExporterManifest.BuildStatefulSet(settings, state.Revision, configuration),
                statefulSet,
                ct);
    }

    private static async Task<TelemetryExporterHistory> HistoryAsync(
        TelemetryExporterCluster cluster,
        TelemetryExporterState state,
        List<TelemetryExporterDestination> destinations,
        Dictionary<string, long> revisions,
        CancellationToken ct)
    {
        IReadOnlyDictionary<string, TelemetryExporterEntry> entries = TelemetryExporterHistory.None.Entries;
        // After a change of the destination its old settings may contain a value that it no longer uses.
        if (state.Content is not null && destinations.Any(destination => destination.Credentials is null))
            entries = TelemetryExporterConfiguration.ReadEntries(await cluster.ReadFilesAsync(state.Revision, ct))
                .Where(entry => state.Applied.TryGetValue(entry.Key, out var applied) &&
                    revisions.TryGetValue(entry.Key, out var revision) && applied.Revision == revision)
                .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        return new TelemetryExporterHistory(
            entries,
            state.LeftOut.ToDictionary(item => item.Key, item => item.Value.Fingerprint, StringComparer.Ordinal));
    }

    /// <summary>The last output of a collector that starts again and again. Too little memory is nobody's setting.</summary>
    private static string? Failure(V1Pod pod)
    {
        var collector = pod.Status?.ContainerStatuses?.FirstOrDefault(container =>
            container.Name == TelemetryExporterManifest.CollectorContainer);
        if (collector is null || collector.Ready || collector.RestartCount < BrokenRestarts)
            return null;
        var ended = collector.State?.Terminated ?? collector.LastState?.Terminated;
        return ended is null || ended.Reason == "OOMKilled" ? null : ended.Message ?? "";
    }

    internal static bool HasRevision(V1StatefulSet statefulSet, long revision) => Revision(statefulSet) == revision;

    private static long Revision(V1StatefulSet statefulSet) =>
        statefulSet.Metadata.Annotations?.TryGetValue(TelemetryExporterManifest.RevisionKey, out var value) == true &&
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var revision)
            ? revision
            : 0;

    /// <summary>
    ///     Ready is not enough: the senders may not know the last pod yet, and the next revision begins with the other one.
    /// </summary>
    private static bool IsRolledOut(V1StatefulSet statefulSet) => statefulSet.Status is { } status &&
        status.ObservedGeneration >= statefulSet.Metadata.Generation &&
        status.UpdatedReplicas == statefulSet.Spec.Replicas && status.AvailableReplicas == statefulSet.Spec.Replicas &&
        status.Replicas == statefulSet.Spec.Replicas;

    /// <summary>The size of the volumes that exist. A larger setting applies only to a new exporter.</summary>
    private static long StorageBytes(V1StatefulSet? statefulSet, TelemetryExporterSettings settings) => statefulSet
        ?.Spec
        .VolumeClaimTemplates
        ?.FirstOrDefault(claim => claim.Metadata.Name == TelemetryExporterManifest.QueueVolume)
        ?.Spec
        .Resources
        ?.Requests
        ?.TryGetValue("storage", out var size) == true
        ? (long)size.ToDecimal()
        : (long)settings.StorageGib << 30;

    private static string Content(TelemetryExporterSettings settings, TelemetryExporterConfiguration configuration)
    {
        var text = new StringBuilder(
            KubernetesJson.Serialize(TelemetryExporterManifest.BuildStatefulSet(settings, 0, configuration)));
        foreach (var file in configuration.Files.OrderBy(file => file.Key, StringComparer.Ordinal))
            text.Append('\n').Append(file.Key).Append('\n').Append(file.Value);
        foreach (var queue in configuration.Queues)
            text.Append('\n').Append(queue);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }
}

internal sealed class TelemetryExporterReconciliationService(
    IServiceScopeFactory scopes,
    ILogger<TelemetryExporterReconciliationService> logger
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<RunTelemetryExporterPass>()(
                    scope.ServiceProvider.GetRequiredService<TelemetryExporterReconciler>().RunAsync,
                    stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (TelemetryExporterOwnershipException exception)
            {
                logger.LogError("The telemetry exporter cannot run: {Reason}", exception.Message);
            }
            catch (Exception exception)
            {
                // An answer of Kubernetes can repeat a Secret that it refused.
                logger.LogWarning(
                    "The telemetry exporter reconciliation will retry after {FailureType}.",
                    exception.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
