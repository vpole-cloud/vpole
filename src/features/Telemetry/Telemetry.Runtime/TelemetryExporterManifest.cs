// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Text;
using k8s.Models;
using Pole.Features.Core.Kubernetes;

namespace Pole.Features.Telemetry.Runtime;

/// <param name="Image">OpenTelemetry Collector, the Kubernetes distribution.</param>
/// <param name="CleanupImage">An image with BusyBox, for the init containers. The collector image has no shell.</param>
/// <param name="Namespace">Belongs to vPole alone.</param>
/// <param name="StorageClassName">Null uses the default class of the cluster.</param>
/// <param name="StorageGib">Size of the volume of each pod. It decides how many destinations fit.</param>
public sealed record TelemetryExporterSettings(
    string Image,
    string CleanupImage,
    string Namespace,
    string? StorageClassName,
    int StorageGib
)
{
    public const string DefaultImage
        = "ghcr.io/open-telemetry/opentelemetry-collector-releases/opentelemetry-collector-k8s:0.167.0" +
        "@sha256:53f16a8cca602d54c74f5f54da68911ee3a18c04a7ad3be7ef8ec5877c50fa51";

    public const string DefaultCleanupImage = "docker.io/library/busybox:1.37.0" +
        "@sha256:5b0da975d434fb4475a57a353c505122dffbe8b066b7414a3a4391e20bc41028";
}

/// <summary>
///     The exporter: it routes telemetry of all tenants to their destinations and keeps what a destination does not
///     accept yet on a volume. It has no Kubernetes identity, because tenants choose the addresses that it calls.
/// </summary>
public static class TelemetryExporterManifest
{
    /// <summary>The chart of the agent and the receiver connects to this Service.</summary>
    public const string Name = "vpole-telemetry-exporter";

    public const string TlsSecretName = Name + "-tls";
    public const int Replicas = 2;

    // A destination that does not answer keeps the requests of its queues in memory: 11 MB for each queue were measured with
    // requests of full size. More than the maximum is not reserved for it; the exporter then refuses data until it can
    // send some, and the agent waits.
    private const int BaseMemoryMib = 512;
    private const int MemoryMibPerQueue = 12;
    private const int MaximumMemoryMib = 4096;

    private const long UserId = 10001;
    private const string ConfigurationDirectory = "/etc/vpole-telemetry/config";
    private const string QueueListDirectory = "/etc/vpole-telemetry/queues";
    private const string QueueList = "queues.txt";

    // The collector never deletes the queue of a removed destination, and its data must not outlive the destination.
    private const string CleanupScript = $$"""
                                           set -eu
                                           test -r {{QueueListDirectory}}/{{QueueList}}
                                           cd {{TelemetryExporterConfiguration.StateDirectory}}
                                           for file in exporter_*; do
                                             if [ -f "$file" ] && ! grep -qxF -- "$file" {{QueueListDirectory}}/{{QueueList}}; then rm -- "$file"; fi
                                           done
                                           """;

    /// <summary>
    ///     The collector starts when the network policy of the pod is in effect. On K3s a new pod runs before its rules
    ///     exist, and a connection from that time stays open. The API server shows it: it always listens,
    ///     and the policy does not allow it. If it still answers, for example because its public address is not in the
    ///     cluster settings, the exporter does not start. The answer of the DNS server proves that the network of the pod
    ///     works, so that a closed port means the policy. It is asked for a name of the cluster, which it knows itself.
    ///     Before that, nc has to reach a port of the pod itself: without nc, every address looks closed.
    /// </summary>
    private const string NetworkScript = """
                                         set -eu
                                         # The shell is process 1 and ignores a signal without a handler.
                                         trap 'exit 1' TERM
                                         nc -l -s 127.0.0.1 -p 50000 </dev/null >/dev/null 2>&1 &
                                         tries=0
                                         until nc -z -w 2 127.0.0.1 50000 2>/dev/null; do
                                           tries=$((tries + 1))
                                           if [ "$tries" -ge 5 ]; then
                                             echo "Failed: nc of this image cannot open a connection."
                                             exit 1
                                           fi
                                           sleep 1
                                         done
                                         name=$(awk '$1 == "search" { print $2; exit }' /etc/resolv.conf)
                                         closed=0
                                         while [ "$closed" -lt 3 ]; do
                                           if ! nslookup "${name:-cluster.local}" | grep -q '^Server:'; then
                                             closed=0
                                             echo "Waiting: the DNS server does not answer."
                                           elif nc -z -w 2 "$KUBERNETES_SERVICE_HOST" "$KUBERNETES_SERVICE_PORT"; then
                                             closed=0
                                             echo "Waiting: the API server is still reachable."
                                           else
                                             closed=$((closed + 1))
                                             echo "Closed: check $closed of 3."
                                           fi
                                           sleep 1
                                         done
                                         """;

    /// <summary>On the Secrets and the StatefulSet: which revision they belong to.</summary>
    public const string RevisionKey = PoleMetadataKeys.Prefix + "telemetry-exporter-revision";

    internal const string CollectorContainer = "collector";
    internal const string NetworkContainer = "wait-for-network-policy";
    internal const string QueueVolume = "queue";

    /// <summary>On every object of the exporter. An object without them is not touched.</summary>
    internal static Dictionary<string, string> Labels => new() { ["app.kubernetes.io/name"] = Name };

    /// <summary>The names that senders may use. The chart uses the first one.</summary>
    internal static IReadOnlyList<string> ServerNames(TelemetryExporterSettings settings) =>
    [
        $"{Name}.{settings.Namespace}.svc", $"{Name}.{settings.Namespace}.svc.cluster.local",
    ];

    internal static V1ObjectMeta Metadata(TelemetryExporterSettings settings, string name) => new()
        { Name = name, NamespaceProperty = settings.Namespace, Labels = Labels };

    internal static V1Namespace BuildNamespace(TelemetryExporterSettings settings) => new()
    {
        ApiVersion = "v1",
        Kind = "Namespace",
        Metadata = new V1ObjectMeta
        {
            Name = settings.Namespace,
            Labels = new Dictionary<string, string>(Labels) { ["pod-security.kubernetes.io/enforce"] = "restricted" },
        },
    };

    /// <summary>
    ///     The Secrets of one revision. They never change, so a pod that restarts during a rollout reads the configuration
    ///     of its own revision.
    /// </summary>
    public static IReadOnlyList<V1Secret> BuildConfiguration(
        TelemetryExporterSettings settings,
        long revision,
        TelemetryExporterConfiguration configuration) =>
    [
        .. configuration.Files
            .OrderBy(file => file.Key, StringComparer.Ordinal)
            .Append(KeyValuePair.Create(QueueList, string.Concat(configuration.Queues.Select(queue => queue + "\n"))))
            .Select(file => new V1Secret
            {
                ApiVersion = "v1",
                Kind = "Secret",
                Metadata = new V1ObjectMeta
                {
                    Name = SecretName(revision, file.Key),
                    NamespaceProperty = settings.Namespace,
                    Labels = new Dictionary<string, string>(Labels) { [RevisionKey] = Text(revision) },
                },
                Type = "Opaque",
                Immutable = true,
                Data = new Dictionary<string, byte[]> { [file.Key] = Encoding.UTF8.GetBytes(file.Value) },
            }),
    ];

    /// <summary>A headless Service, so that senders know both pods and use the other one while one is replaced.</summary>
    public static V1Service BuildService(TelemetryExporterSettings settings) => new()
    {
        ApiVersion = "v1",
        Kind = "Service",
        Metadata = new V1ObjectMeta { Name = Name, NamespaceProperty = settings.Namespace, Labels = Labels },
        Spec = new V1ServiceSpec
        {
            ClusterIP = "None",
            Selector = Labels,
            Ports =
            [
                new V1ServicePort
                {
                    Name = "otlp-grpc",
                    Port = TelemetryExporterConfiguration.OtlpPort,
                    TargetPort = TelemetryExporterConfiguration.OtlpPort,
                },
            ],
        },
    };

    public static V1StatefulSet BuildStatefulSet(
        TelemetryExporterSettings settings,
        long revision,
        TelemetryExporterConfiguration configuration) => new()
    {
        ApiVersion = "apps/v1",
        Kind = "StatefulSet",
        Metadata = new V1ObjectMeta
        {
            Name = Name,
            NamespaceProperty = settings.Namespace,
            Labels = Labels,
            Annotations = new Dictionary<string, string> { [RevisionKey] = Text(revision) },
        },
        Spec = new V1StatefulSetSpec
        {
            Replicas = Replicas,
            ServiceName = Name,
            // Updates still replace one pod at a time. With the default policy, a pod that never became ready would also
            // stop the update that repairs it.
            PodManagementPolicy = "Parallel",
            // The queues hold data of tenants.
            PersistentVolumeClaimRetentionPolicy = new V1StatefulSetPersistentVolumeClaimRetentionPolicy
            {
                WhenDeleted = "Delete",
                WhenScaled = "Retain",
            },
            Selector = new V1LabelSelector { MatchLabels = Labels },
            Template = new V1PodTemplateSpec
            {
                Metadata = new V1ObjectMeta { Labels = Labels },
                Spec = BuildPod(settings, revision, configuration),
            },
            VolumeClaimTemplates =
            [
                new V1PersistentVolumeClaim
                {
                    Metadata = new V1ObjectMeta { Name = QueueVolume },
                    Spec = new V1PersistentVolumeClaimSpec
                    {
                        AccessModes = ["ReadWriteOnce"],
                        StorageClassName = settings.StorageClassName,
                        Resources = new V1VolumeResourceRequirements
                        {
                            Requests = new Dictionary<string, ResourceQuantity>
                            {
                                ["storage"] = new(
                                    string.Create(CultureInfo.InvariantCulture, $"{settings.StorageGib}Gi")),
                            },
                        },
                    },
                },
            ],
        },
    };

    private static V1PodSpec BuildPod(
        TelemetryExporterSettings settings,
        long revision,
        TelemetryExporterConfiguration configuration)
    {
        string[] files = [.. configuration.Files.Keys.Order(StringComparer.Ordinal)];
        var memory = Math.Min(BaseMemoryMib + MemoryMibPerQueue * configuration.Queues.Count, MaximumMemoryMib);
        var queue = new V1VolumeMount { Name = QueueVolume, MountPath = TelemetryExporterConfiguration.StateDirectory };
        return new V1PodSpec
        {
            AutomountServiceAccountToken = false,
            EnableServiceLinks = false,
            SecurityContext = RestrictedPodSecurity.Pod(UserId, UserId),
            TopologySpreadConstraints =
            [
                new V1TopologySpreadConstraint
                {
                    MaxSkew = 1,
                    TopologyKey = "kubernetes.io/hostname",
                    WhenUnsatisfiable = "ScheduleAnyway",
                    LabelSelector = new V1LabelSelector { MatchLabels = Labels },
                },
            ],
            InitContainers =
            [
                new V1Container
                {
                    Name = "remove-unused-queues",
                    Image = settings.CleanupImage,
                    Command = ["sh", "-c", CleanupScript],
                    SecurityContext = RestrictedPodSecurity.Container(readOnlyRootFilesystem: true),
                    Resources = Resources("10m", "16Mi", "64Mi"),
                    VolumeMounts =
                    [
                        queue,
                        new V1VolumeMount
                            { Name = "queue-list", MountPath = QueueListDirectory, ReadOnlyProperty = true },
                    ],
                },
                new V1Container
                {
                    Name = NetworkContainer,
                    Image = settings.CleanupImage,
                    Command = ["sh", "-c", NetworkScript],
                    SecurityContext = RestrictedPodSecurity.Container(readOnlyRootFilesystem: true),
                    Resources = Resources("10m", "16Mi", "64Mi"),
                },
            ],
            Containers =
            [
                new V1Container
                {
                    Name = CollectorContainer,
                    Image = settings.Image,
                    // The reconciler finds the destination that stops the exporter in the last lines of the log.
                    TerminationMessagePolicy = "FallbackToLogsOnError",
                    Args = [.. files.Select(file => $"--config={ConfigurationDirectory}/{file}")],
                    Env =
                    [
                        new V1EnvVar
                        {
                            Name = "POD_IP",
                            ValueFrom = new V1EnvVarSource
                            {
                                FieldRef = new V1ObjectFieldSelector { FieldPath = "status.podIP" },
                            },
                        },
                    ],
                    Ports =
                    [
                        new V1ContainerPort
                        {
                            Name = "otlp-grpc",
                            ContainerPort = TelemetryExporterConfiguration.OtlpPort,
                        },
                    ],
                    ReadinessProbe = new V1Probe
                    {
                        HttpGet = new V1HTTPGetAction
                        {
                            Path = "/",
                            Port = TelemetryExporterConfiguration.HealthPort,
                        },
                        PeriodSeconds = 2,
                    },
                    SecurityContext = RestrictedPodSecurity.Container(readOnlyRootFilesystem: true),
                    Resources = Resources("100m", "256Mi", string.Create(CultureInfo.InvariantCulture, $"{memory}Mi")),
                    VolumeMounts =
                    [
                        queue,
                        new V1VolumeMount
                            { Name = "config", MountPath = ConfigurationDirectory, ReadOnlyProperty = true },
                        new V1VolumeMount
                        {
                            Name = "tls",
                            MountPath = TelemetryExporterConfiguration.TlsDirectory,
                            ReadOnlyProperty = true,
                        },
                    ],
                },
            ],
            Volumes =
            [
                new V1Volume
                {
                    Name = "config",
                    Projected = new V1ProjectedVolumeSource
                    {
                        Sources =
                        [
                            .. files.Select(file => new V1VolumeProjection
                            {
                                Secret = new V1SecretProjection { Name = SecretName(revision, file) },
                            }),
                        ],
                    },
                },
                new V1Volume
                {
                    Name = "queue-list",
                    Secret = new V1SecretVolumeSource { SecretName = SecretName(revision, QueueList) },
                },
                new V1Volume { Name = "tls", Secret = new V1SecretVolumeSource { SecretName = TlsSecretName } },
            ],
        };
    }

    private static V1ResourceRequirements Resources(
        string cpu,
        string memory,
        string memoryLimit) => new()
    {
        Requests = new Dictionary<string, ResourceQuantity> { ["cpu"] = new(cpu), ["memory"] = new(memory) },
        Limits = new Dictionary<string, ResourceQuantity> { ["memory"] = new(memoryLimit) },
    };

    private static string SecretName(long revision, string file) =>
        $"{Name}-r{Text(revision)}-{Path.GetFileNameWithoutExtension(file)}";

    private static string Text(long revision) => revision.ToString(CultureInfo.InvariantCulture);
}
