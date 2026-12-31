// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text;
using System.Text.RegularExpressions;
using k8s;
using k8s.Models;
using Xunit;

namespace Pole.Testing;

[Collection(CollectionName)]
public abstract class KubernetesIntegrationTestBase(
    KubernetesClusterFixture fixture,
    TestTimings? timings = null
) : IAsyncLifetime
{
    public const string CollectionName = "kubernetes-integration-tests";
    public const string NamespaceOwnerLabel = TestRunIdentity.OwnerLabel;
    public const string NamespaceWorktreeLabel = TestRunIdentity.WorktreeLabel;
    public const string NamespaceRunLabel = TestRunIdentity.RunLabel;
    public const string NamespaceOwner = TestRunIdentity.Owner;
    private string? _namespaceUid;
    private string? _runId;

    private TestTimings? _timings = timings;

    protected TestTimings Timings => _timings ??= new TestTimings(GetType());
    protected IKubernetes Kubernetes => fixture.Client;
    protected KubernetesLabTarget Target => fixture.Target;
    protected string NamespaceName { get; private set; } = null!;

    public virtual async Task InitializeAsync()
    {
        using var timing = Timings.Measure("kubernetes.namespace.create");
        _runId = fixture.Identity.RunId;
        NamespaceName = fixture.Identity.CreateNamespaceName("k8s");

        var created = await Kubernetes.CoreV1.CreateNamespaceAsync(
            new V1Namespace
            {
                Metadata = new V1ObjectMeta
                {
                    Name = NamespaceName,
                    // Runtime cells enforce this level, so a pod that violates it must fail here too.
                    Labels = new Dictionary<string, string>(fixture.Identity.NamespaceLabels, StringComparer.Ordinal)
                    {
                        ["pod-security.kubernetes.io/enforce"] = "restricted",
                    },
                },
            });
        _namespaceUid = created.Metadata.Uid;
    }

    public virtual async Task DisposeAsync()
    {
        using var timing = Timings.Measure("kubernetes.namespace.dispose");
        if (string.IsNullOrWhiteSpace(NamespaceName) || string.IsNullOrWhiteSpace(_namespaceUid) ||
            string.IsNullOrWhiteSpace(_runId))
            return;

        if (await OwnedTestNamespace.RequestDeletionAsync(
                Kubernetes,
                NamespaceName,
                _namespaceUid,
                fixture.Identity,
                $"on target '{Target.Key}'",
                Timings))
            fixture.TrackNamespaceDeletion(NamespaceName, _namespaceUid);
    }

    /// <summary>
    ///     Reads <c>/metrics</c> of a pod through the API server. It connects to the pod's address, as a collector does; a
    ///     port-forward would also reach a listener that is bound only to the loopback address.
    /// </summary>
    protected async Task<string> ReadPodMetricsAsync(
        string podName,
        int port,
        CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await using var stream = await Kubernetes.CoreV1.ConnectGetNamespacedPodProxyWithPathAsync(
            $"{podName}:{port}",
            NamespaceName,
            "metrics",
            cancellationToken: timeout.Token);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(timeout.Token);
    }

    protected async Task<TimeoutException> CreateTimeoutExceptionAsync(string message, Exception? innerException = null)
    {
        var diagnostics = new StringBuilder();
        diagnostics.AppendLine($"Target: {Target.Key}; namespace: {NamespaceName}");
        var podStates = PodStartStates.Unavailable;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var namespaceResource = await Kubernetes.CoreV1.ReadNamespaceAsync(
                NamespaceName,
                cancellationToken: timeout.Token);
            diagnostics.AppendLine($"Namespace phase: {namespaceResource.Status?.Phase ?? "unknown"}");

            var pods = await Kubernetes.CoreV1.ListNamespacedPodAsync(NamespaceName, cancellationToken: timeout.Token);
            podStates = PodStartStates.Describe(pods.Items, []);
            foreach (var pod in pods.Items.Take(12))
            {
                var containers = pod.Status?.ContainerStatuses ?? [];
                diagnostics.AppendLine(
                    $"Pod {pod.Metadata.Name}: phase={pod.Status?.Phase ?? "unknown"}; " +
                    $"node={pod.Spec?.NodeName ?? "unassigned"}; " +
                    $"containers={string.Join(",", containers.Select(status =>
                        $"{status.Name}:ready={status.Ready}:restarts={status.RestartCount}:" +
                        $"waiting={status.State?.Waiting?.Reason ?? "-"}:terminated={status.State?.Terminated?.Reason ?? "-"}"))}");
            }

            var deployments = await Kubernetes.AppsV1.ListNamespacedDeploymentAsync(
                NamespaceName,
                cancellationToken: timeout.Token);
            foreach (var deployment in deployments.Items.Take(12))
                diagnostics.AppendLine(
                    $"Deployment {deployment.Metadata.Name}: desired={deployment.Spec.Replicas}; " +
                    $"current={deployment.Status.Replicas}; ready={deployment.Status.ReadyReplicas}; " +
                    $"available={deployment.Status.AvailableReplicas}");

            var statefulSets = await Kubernetes.AppsV1.ListNamespacedStatefulSetAsync(
                NamespaceName,
                cancellationToken: timeout.Token);
            foreach (var statefulSet in statefulSets.Items.Take(12))
                diagnostics.AppendLine(
                    $"StatefulSet {statefulSet.Metadata.Name}: desired={statefulSet.Spec.Replicas}; " +
                    $"current={statefulSet.Status.CurrentReplicas}; ready={statefulSet.Status.ReadyReplicas}");

            var events = await Kubernetes.CoreV1.ListNamespacedEventAsync(
                NamespaceName,
                cancellationToken: timeout.Token);
            podStates = PodStartStates.Describe(pods.Items, events.Items.Select(item => item.Message));
            foreach (var item in events.Items.TakeLast(20))
                diagnostics.AppendLine(
                    $"Event {item.Type}/{item.Reason}: {item.InvolvedObject.Kind}/{item.InvolvedObject.Name}: " +
                    item.Message);
        }
        catch (Exception exception)
        {
            diagnostics.AppendLine($"Diagnostic collection failed: {exception.GetType().Name}");
        }

        var safeDiagnostics = SanitizeDiagnostic(diagnostics.ToString());
        if (safeDiagnostics.Length > 8_000)
            safeDiagnostics = safeDiagnostics[..8_000] + "<truncated>";
        // CI publishes only this last line, so nothing may cut or follow it.
        return new TimeoutException(
            $"{message}{Environment.NewLine}{safeDiagnostics.TrimEnd()}{Environment.NewLine}{podStates}",
            innerException);
    }

    public static string SanitizeDiagnostic(string value)
    {
        if (string.IsNullOrEmpty(value))
            return value;

        var sanitized = Regex.Replace(
            value,
            @"(?i)\b(authorization|password|passwd|token|secret|connection[-_ ]?string)\b[\""']?\s*[:=]\s*[\""']?[^\""'\s,;}]+",
            "$1=<redacted>");
        sanitized = Regex.Replace(sanitized, @"(?i)\bbearer\s+[^\s]+", "Bearer <redacted>");
        sanitized = Regex.Replace(sanitized, @"(?i)(https?://)[^/@\s:]+:[^/@\s]+@", "$1<redacted>@");
        sanitized = Regex.Replace(sanitized, @"\beyJ[A-Za-z0-9_-]{16,}(?:\.[A-Za-z0-9_-]+){1,2}\b", "<redacted-jwt>");
        sanitized = Regex.Replace(sanitized, @"\b[A-Za-z0-9+/=_-]{48,}\b", "<redacted-value>");
        return sanitized;
    }
}
