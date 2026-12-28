// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Telemetry.Contracts;

namespace Pole.Features.Telemetry.Runtime;

/// <summary>The addresses of a host, or an exception of the resolver.</summary>
public delegate Task<IPAddress[]> ResolveTelemetryHost(string host, CancellationToken cancellationToken);

/// <summary>
///     Reads from the logs of the exporter and of the receiver what happened since the last check. Every line there is a
///     difference, so a pod that starts again needs no special care.
/// </summary>
public sealed class TelemetryDeliveryReader(
    LookupDefaultDeploymentTarget lookupTarget,
    IKubernetesClientProvider clients,
    IOptions<TelemetryExporterOptions> options,
    ResolveTelemetryHost resolve,
    TimeProvider time,
    ILogger<TelemetryDeliveryReader> logger
)
{
    // Kubernetes keeps the newest ones. A limit in bytes would keep the oldest, which can all be read already.
    private const int MaximumLines = 20_000;

    /// <summary>A line can repeat a long answer of a destination.</summary>
    internal const int LongestLine = 1024 * 1024;

    // Each host belongs to a tenant, and a slow DNS server holds a thread.
    private const int LookupsAtOnce = 8;

    // Older lines can belong to a state that vPole has forgotten.
    private static readonly TimeSpan FirstLook = TimeSpan.FromMinutes(1);

    // The clock of a node is not the one of vPole.
    private static readonly TimeSpan ClockDifference = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LongestRead = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LongestLookup = TimeSpan.FromSeconds(3);

    /// <returns>Null when no pod of the exporter is ready.</returns>
    public async Task<TelemetryExporterObservation?> ReadAsync(TelemetryDeliveryCheck check, CancellationToken ct)
    {
        if ((await lookupTarget(ct)).Value is not DeploymentTargetLookupDto
            {
                Enabled: true, DeletionRequested: false
            } target)
            return new TelemetryExporterStopped();
        var client = await clients.GetAsync(target.Id, ct);
        var settings = options.Value.ToSettings();
        var cluster = new TelemetryExporterCluster(client, settings);
        // A rollout or pods that do not start leave the number of replicas as it is.
        if (await FindStatefulSetAsync(cluster, ct) is not { Spec.Replicas: not 0 } statefulSet)
            return new TelemetryExporterStopped();
        // Without a ready pod, for example at the first start, an exporter that was stopped still counts as stopped.
        TelemetryExporterObservation? unreadable
            = statefulSet.Status?.ReadyReplicas > 0 ? new TelemetryExporterUnreadable() : null;
        var state = (await cluster.ReadStateAsync(ct)).State;
        if (state.Content is null ||
            target.WorkloadConfiguration.NetworkSources.Get(TelemetryExporterReconciler.CollectorSourceName) is not
                DeploymentTargetPodNetworkSourceDto collector)
            return unreadable;

        var positions = ImmutableDictionary.CreateBuilder<string, DateTime>(StringComparer.Ordinal);
        var log = new TelemetryDeliveryLog();
        // A pod of an older revision tells about older settings.
        var pods = TelemetryExporterReconciler.HasRevision(statefulSet, state.Revision)
            ? (await cluster.ListPodsAsync(ct)).Where(pod => TelemetryExporterCluster.IsUpdated(pod, statefulSet))
            : [];
        var answered = await ReadAsync(client, pods, check, positions, line => log.Read(line.Text), ct);
        if (!answered)
            return unreadable;

        var dropped = ImmutableArray.CreateBuilder<DroppedTelemetry>();
        if (await TelemetryCollectorChart.FindAsync(client, collector.Namespace, ct) is { } chart)
            await ReadAsync(
                client,
                (await client.CoreV1.ListNamespacedPodAsync(
                    collector.Namespace,
                    labelSelector: string.Join(
                        ',',
                        chart.Receiver.Spec.Selector.MatchLabels.Select(label => $"{label.Key}={label.Value}")),
                    cancellationToken: ct)).Items,
                check,
                positions,
                line =>
                {
                    if (TelemetryDropLog.Read(line) is { } drop)
                        dropped.Add(drop);
                },
                ct);

        return new TelemetryDeliveryObservation(
            positions.ToImmutable(),
            await ExplainAsync(
                Destinations(state, log),
                cluster,
                state.Revision,
                TelemetryExporterNetworkPolicy.Build(
                    settings,
                    collector.Namespace,
                    target.WorkloadConfiguration.NetworkDestinations),
                ct),
            dropped.ToImmutable());
    }

    private static async Task<V1StatefulSet?> FindStatefulSetAsync(
        TelemetryExporterCluster cluster,
        CancellationToken ct)
    {
        try
        {
            return await cluster.ReadStatefulSetAsync(ct);
        }
        catch (TelemetryExporterOwnershipException)
        {
            // vPole does not start its own beside it.
            return null;
        }
    }

    /// <summary>The tenant learns whether it can correct the settings, and nothing about the installation.</summary>
    internal static TelemetryDeliveryFailure Explain(TelemetryDestinationProblem problem) => problem switch
    {
        TelemetryDestinationProblem.HeaderValue or TelemetryDestinationProblem.HeadersTooLarge
            or TelemetryDestinationProblem.CertificateAuthority
            or TelemetryDestinationProblem.StopsExporter => TelemetryDeliveryFailure.SettingsUnusable,
        TelemetryDestinationProblem.CredentialsUnavailable or TelemetryDestinationProblem.NoCapacity =>
            TelemetryDeliveryFailure.CollectorUnavailable,
        _ => TelemetryDeliveryFailure.Unknown,
    };

    /// <returns>Whether at least one pod has answered.</returns>
    private async Task<bool> ReadAsync(
        IKubernetes client,
        IEnumerable<V1Pod> pods,
        TelemetryDeliveryCheck check,
        ImmutableDictionary<string, DateTime>.Builder positions,
        Action<TelemetryLogLine> read,
        CancellationToken ct)
    {
        var answered = false;
        foreach (var pod in pods)
        {
            var now = time.GetUtcNow().UtcDateTime;
            var known = check.ReadUntil.TryGetValue(pod.Metadata.Uid, out var position);
            var after = known ? position : now - FirstLook;
            // Also when it cannot be read now: its lines wait.
            positions[pod.Metadata.Uid] = after;
            if (pod.Status?.ContainerStatuses?.Any(container =>
                    container.Name == TelemetryExporterManifest.CollectorContainer &&
                    container.State?.Running is not null) != true)
                continue;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(LongestRead);
            try
            {
                await using var stream = await client.CoreV1.ReadNamespacedPodLogAsync(
                    pod.Metadata.Name,
                    pod.Metadata.NamespaceProperty,
                    container: TelemetryExporterManifest.CollectorContainer,
                    sinceSeconds: (int)Math.Clamp((now - after + ClockDifference).TotalSeconds, 1, int.MaxValue),
                    tailLines: MaximumLines,
                    timestamps: true,
                    cancellationToken: limit.Token);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                await foreach (var text in ReadLinesAsync(reader, limit.Token))
                {
                    // The answer can begin with a part of a line, which is text of a destination. A time in the future
                    // would hide every later line.
                    if (TelemetryLogLine.Parse(text) is not { } line || line.AtUtc <= after ||
                        line.AtUtc > now + ClockDifference)
                        continue;
                    read(line);
                    if (line.AtUtc > positions[pod.Metadata.Uid])
                        positions[pod.Metadata.Uid] = line.AtUtc;
                }

                answered = true;
            }
            catch (Exception exception) when
                (exception is HttpOperationException or HttpRequestException or IOException ||
                 (exception is OperationCanceledException && !ct.IsCancellationRequested))
            {
                logger.LogWarning(
                    "The log of the telemetry pod {Pod} cannot be read ({FailureType} {Status}). vPole needs the right to get pods/log in its namespace.",
                    pod.Metadata.Name,
                    exception.GetType().Name,
                    (exception as HttpOperationException)?.Response?.StatusCode);
            }
        }

        return answered;
    }

    /// <summary>Only the beginning of a line that is too long.</summary>
    internal static async IAsyncEnumerable<string> ReadLinesAsync(
        TextReader reader,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var buffer = new char[16 * 1024];
        var line = new StringBuilder();
        while (await reader.ReadAsync(buffer, ct) is var count and > 0)
        {
            var rest = buffer.AsMemory(0, count);
            while (rest.Span.IndexOf('\n') is var end and >= 0)
            {
                Append(rest[..end]);
                yield return line.ToString();
                line.Clear();
                rest = rest[(end + 1)..];
            }

            Append(rest);
        }

        if (line.Length > 0)
            yield return line.ToString();

        void Append(ReadOnlyMemory<char> part) => line.Append(part[..Math.Min(part.Length, LongestLine - line.Length)]);
    }

    private static ImmutableDictionary<string, TelemetryDestinationObservation> Destinations(
        TelemetryExporterState state,
        TelemetryDeliveryLog log)
    {
        var destinations
            = ImmutableDictionary.CreateBuilder<string, TelemetryDestinationObservation>(StringComparer.Ordinal);
        foreach (var (id, applied) in state.Applied)
        {
            destinations[id] = new RunningTelemetryDestination(
                applied.SettingsSince,
                Signal(applied.Signals.Logs, TelemetrySignalKind.Logs),
                Signal(applied.Signals.Metrics, TelemetrySignalKind.Metrics),
                Signal(applied.Signals.Traces, TelemetrySignalKind.Traces));
            continue;

            TelemetrySignalObservation? Signal(bool used, TelemetrySignalKind kind) => used
                ? log.Find(id, kind) ?? new TelemetrySignalObservation(false, false, false, null)
                : null;
        }

        foreach (var (id, problem) in state.Rejected)
            destinations[id] = new StoppedTelemetryDestination(Explain(problem));
        foreach (var id in state.Denied)
            destinations[id] = new StoppedTelemetryDestination(TelemetryDeliveryFailure.SecretNotReadable);
        return destinations.ToImmutable();
    }

    /// <summary>
    ///     A connection that the network policy closes looks like a server that does not answer. The policy checks the
    ///     address itself, so a name that vPole resolves differently makes only this explanation wrong.
    /// </summary>
    private async Task<ImmutableDictionary<string, TelemetryDestinationObservation>> ExplainAsync(
        ImmutableDictionary<string, TelemetryDestinationObservation> destinations,
        TelemetryExporterCluster cluster,
        long revision,
        V1NetworkPolicy policy,
        CancellationToken ct)
    {
        var silent = destinations.Where(item => item.Value is RunningTelemetryDestination running &&
                Signals(running).Any(signal => signal?.Failure == TelemetryDeliveryFailure.NoAnswer))
            .Select(item => item.Key)
            .ToArray();
        if (silent.Length == 0)
            return destinations;
        var entries = TelemetryExporterConfiguration.ReadEntries(await cluster.ReadFilesAsync(revision, ct));
        var closed = new ConcurrentBag<string>();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(LongestLookup);
        try
        {
            await Parallel.ForEachAsync(
                silent,
                new ParallelOptions { MaxDegreeOfParallelism = LookupsAtOnce, CancellationToken = limit.Token },
                async (id, token) =>
                {
                    if (entries.TryGetValue(id, out var entry) && entry.Endpoint() is { } endpoint &&
                        await IsClosedAsync(endpoint, policy, token))
                        closed.Add(id);
                });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The other destinations keep the reason that nobody answers.
        }

        return destinations.SetItems(
            closed.Select(id => KeyValuePair.Create(id, Close((RunningTelemetryDestination)destinations[id]))));
    }

    private async Task<bool> IsClosedAsync(
        Uri endpoint,
        V1NetworkPolicy policy,
        CancellationToken ct)
    {
        try
        {
            var addresses = IPAddress.TryParse(endpoint.DnsSafeHost, out var literal)
                ? [literal]
                : await resolve(endpoint.DnsSafeHost, ct);
            return addresses.Length > 0 && addresses.All(address =>
                TelemetryExporterNetworkPolicy.Closes(policy, address, endpoint.Port));
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException
                                              or ArgumentException)
        {
            return false;
        }
    }

    private static TelemetryDestinationObservation Close(RunningTelemetryDestination running)
    {
        return running with
        {
            Logs = Signal(running.Logs), Metrics = Signal(running.Metrics), Traces = Signal(running.Traces),
        };

        static TelemetrySignalObservation? Signal(TelemetrySignalObservation? signal) =>
            signal?.Failure == TelemetryDeliveryFailure.NoAnswer
                ? signal with { Failure = TelemetryDeliveryFailure.AddressNotAllowed }
                : signal;
    }

    private static TelemetrySignalObservation?[] Signals(RunningTelemetryDestination running) =>
        [running.Logs, running.Metrics, running.Traces];
}

internal sealed class TelemetryDeliveryCheckService(
    IServiceScopeFactory scopes,
    ILogger<TelemetryDeliveryCheckService> logger
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<RunTelemetryDeliveryCheck>()(
                    scope.ServiceProvider.GetRequiredService<TelemetryDeliveryReader>().ReadAsync,
                    stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                // An answer of Kubernetes can repeat a Secret that it refused.
                logger.LogWarning(
                    "The check of the telemetry deliveries will retry after {FailureType}.",
                    exception.GetType().Name);
            }
    }
}
