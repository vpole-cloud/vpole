// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.WebServices.Domain;
using Pole.KubernetesValidation;
using Pole.Workloads;

namespace Pole.Features.WebServices.Application.Kubernetes;

public abstract record WebServiceDeploymentMetadata(
    long Revision,
    DateTime RequestedAtUtc
);

public sealed record WebServiceReleaseDeploymentMetadata(
    string ReleaseId,
    long Revision,
    DateTime RequestedAtUtc
) : WebServiceDeploymentMetadata(Revision, RequestedAtUtc)
{
    public static WebServiceReleaseDeploymentMetadata Create(
        string releaseId,
        long revision,
        DateTime requestedAtUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(releaseId);
        ArgumentOutOfRangeException.ThrowIfLessThan(revision, 1);
        if (requestedAtUtc == default)
            throw new ArgumentException("The request time is required.", nameof(requestedAtUtc));

        return new WebServiceReleaseDeploymentMetadata(releaseId.Trim(), revision, requestedAtUtc);
    }
}

public sealed record WebServiceResourceDeploymentMetadata(
    string ReleaseId,
    long DesiredGeneration,
    long Revision,
    DateTime RequestedAtUtc
) : WebServiceDeploymentMetadata(Revision, RequestedAtUtc)
{
    public static WebServiceResourceDeploymentMetadata Create(
        string releaseId,
        long desiredGeneration,
        long logicalRevision,
        DateTime requestedAtUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(releaseId);
        ArgumentOutOfRangeException.ThrowIfLessThan(desiredGeneration, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(logicalRevision, 1);
        if (requestedAtUtc == default)
            throw new ArgumentException("The request time is required.", nameof(requestedAtUtc));

        return new WebServiceResourceDeploymentMetadata(
            releaseId.Trim(),
            desiredGeneration,
            logicalRevision,
            requestedAtUtc);
    }
}

/// <param name="ConfigurationHash">
///     Keyed hash of the values that the pod loads by reference, so a new value restarts it. Null without such values.
/// </param>
/// <param name="TelemetryReceiverHost">Null when the operator has not opened the way to the telemetry collector.</param>
/// <param name="NetworkPolicyWaitImage">Null when the pods need not wait for their network policy.</param>
public readonly record struct WebServiceInKubernetes(
    WebService WebService,
    string Namespace,
    ResourceDeploymentIngressConfiguration? IngressConfiguration,
    ResourceDeploymentComputeConfiguration ComputeConfiguration,
    int FixedReplicas,
    WorkloadIdentityLabels PlacementIdentity,
    string? ConfigurationHash,
    string? TelemetryReceiverHost,
    string? NetworkPolicyWaitImage
)
{
    public const string RevisionAnnotation = PoleMetadataKeys.Prefix + "revision";
    public const string ConfigurationHashAnnotation = PoleMetadataKeys.Prefix + "configuration-hash";
    public const string RestartRevisionAnnotation = PoleMetadataKeys.Prefix + "restart-revision";

    /// <summary>Service port names start with <c>p</c> and an index, so they cannot take this name.</summary>
    public const string MetricsPortName = "metrics";

    /// <summary>
    ///     Kubernetes counts a started container as ready when nothing checks it. It has to stay up for this time first, so
    ///     that a version that ends at its start does not replace the running one.
    /// </summary>
    internal const int SecondsWithoutReadinessProbe = 10;

    private readonly ImmutableDictionary<string, string> _defaultAnnotations = new Dictionary<string, string>
    {
        { "app.kubernetes.io/managed-by", "pole-server" },
    }.ToImmutableDictionary();

    public ImmutableList<V1EnvVar> ResolvedEnvironment { get; init; } = [];

    private WorkloadTelemetryIdentity TelemetryIdentity =>
        new(
            WebService.Name,
            PlacementIdentity.TenantId,
            PlacementIdentity.ResourceGroupId,
            PlacementIdentity.ResourceId,
            PlacementIdentity.ResourceDeploymentId);

    public string ConfigMapName => BuildConfigMapName(WebService.Name);
    public string IngressName => BuildIngressName(WebService.Name);
    public string ServiceName => BuildServiceName(WebService.Name);
    public string DeploymentName => BuildDeploymentName(WebService.Name);
    public string TlsSecretName => BuildTlsSecretName(WebService.Name);

    public string AutoscalerName => BuildAutoscalerName(WebService.Name);

    public static WebServiceInKubernetes Create(
        WebService webService,
        string kubernetesNamespace,
        ResourceDeploymentIngressConfiguration? ingressConfiguration,
        ResourceDeploymentComputeConfiguration computeConfiguration,
        int fixedReplicas,
        WorkloadIdentityLabels placementIdentity)
    {
        ArgumentNullException.ThrowIfNull(webService);
        ArgumentException.ThrowIfNullOrWhiteSpace(kubernetesNamespace);
        if (webService.Exposure.Mode is WebServiceExposureMode.Public &&
            (ingressConfiguration is null || ingressConfiguration.Hostnames.Count == 0))
            throw new ArgumentException(
                "Public web services require resolved ingress hostnames.",
                nameof(ingressConfiguration));
        if (webService.Exposure.Mode is WebServiceExposureMode.Private && ingressConfiguration is not null)
            throw new ArgumentException(
                "Private web services cannot have ingress configuration.",
                nameof(ingressConfiguration));
        ArgumentNullException.ThrowIfNull(computeConfiguration);
        ArgumentOutOfRangeException.ThrowIfLessThan(fixedReplicas, 1);

        return new WebServiceInKubernetes(
            webService,
            kubernetesNamespace.Trim(),
            ingressConfiguration,
            computeConfiguration,
            fixedReplicas,
            placementIdentity,
            ConfigurationHash: null,
            TelemetryReceiverHost: null,
            NetworkPolicyWaitImage: null);
    }

    private Dictionary<string, string> IdentityLabels() => PlacementIdentity.ToDictionary();

    /// <summary>Whether Kubernetes accepts the names built from this one, at least that of the ConfigMap.</summary>
    /// <remarks>
    ///     Wider than <see cref="WebServiceName" />: objects of a service stored before that rule can still be deleted.
    /// </remarks>
    public static bool AcceptsName(string webServiceName) => webServiceName.Length > 0 &&
        KubernetesValueGuard.IsDnsSubdomain($"web-{webServiceName}-config");

    // Names are unique per kind, so the prefix keeps other kinds with the same name away from these objects.
    public static string BuildDeploymentName(string webServiceName) => AcceptsName(webServiceName)
        ? $"web-{webServiceName}"
        : throw new ArgumentException(
            "Kubernetes accepts no object with this web service name.",
            nameof(webServiceName));

    public static string BuildConfigMapName(string webServiceName) => $"{BuildDeploymentName(webServiceName)}-config";
    public static string BuildIngressName(string webServiceName) => $"{BuildDeploymentName(webServiceName)}-ing";
    public static string BuildServiceName(string webServiceName) => $"{BuildDeploymentName(webServiceName)}-svc";
    public static string BuildTlsSecretName(string webServiceName) => $"{BuildDeploymentName(webServiceName)}-tls";
    public static string BuildAutoscalerName(string webServiceName) => $"{BuildDeploymentName(webServiceName)}-hpa";

    public V1Deployment ToDeployment(WebServiceDeploymentMetadata? deploymentMetadata = null) => new()
    {
        ApiVersion = "apps/v1",
        Kind = "Deployment",
        Metadata = new V1ObjectMeta
        {
            Name = DeploymentName,
            NamespaceProperty = Namespace,
            Labels = IdentityLabels(),
            Annotations = BuildReleaseAnnotations(deploymentMetadata),
        },
        Spec = new V1DeploymentSpec
        {
            Replicas = WebService.Spec.Autoscaling?.MinReplicas ?? FixedReplicas,
            MinReadySeconds = WebService.Spec.Probes.Readiness is null ? SecondsWithoutReadinessProbe : null,
            Selector = new V1LabelSelector
            {
                MatchLabels = IdentityLabels(),
            },
            Template = new V1PodTemplateSpec
            {
                Metadata = new V1ObjectMeta
                {
                    Labels = IdentityLabels(),
                    Annotations = BuildPodTemplateAnnotations(),
                },
                Spec = BuildPodSpec(),
            },
        },
    };

    private V1PodSpec BuildPodSpec()
    {
        if (WebService.Lifecycle is not ActiveWebServiceLifecycle ||
            WebService.Spec.Image.ResolvedImage is not { } image)
            throw new InvalidOperationException("Only an active service with an artifact can render a workload.");

        var expectedNames = WebService.Spec
            .Config
            .ConnectionEnvironmentReferences
            .Keys
            .Concat(WebService.Spec.Config.SecretEnvironmentReferences.Keys)
            .ToArray();
        if (expectedNames.Distinct(StringComparer.Ordinal).Count() != expectedNames.Length ||
            expectedNames.Intersect(WebService.Spec.Config.EnvironmentVariables.Keys, StringComparer.Ordinal).Any() ||
            !expectedNames.Order(StringComparer.Ordinal)
                .SequenceEqual(ResolvedEnvironment.Select(item => item.Name).Order(StringComparer.Ordinal)))
            throw new InvalidOperationException(
                "Logical dependency references must be resolved without environment name collisions before rendering.");
        IReadOnlyList<V1EnvVar> environment =
        [
            .. ResolvedEnvironment,
            .. TelemetryIdentity.ToEnvironment(WebService.Spec.Config.EnvironmentVariables, expectedNames),
        ];
        // Non-root images can still listen on ports below 1024, regardless of the container runtime's default.
        var podSecurity = RestrictedPodSecurity.Pod(WebService.Spec.UserId);
        podSecurity.Sysctls = [new V1Sysctl { Name = "net.ipv4.ip_unprivileged_port_start", Value = "0" }];
        var podSpec = new V1PodSpec
        {
            AutomountServiceAccountToken = false,
            // Kubernetes would add variables for every other Service of the namespace, which nobody has configured.
            EnableServiceLinks = false,
            SecurityContext = podSecurity,
            ImagePullSecrets = image.SecretName is null
                ? null
                : [new V1LocalObjectReference { Name = image.SecretName }],
            InitContainers = NetworkPolicyWait.ForWorkload(NetworkPolicyWaitImage),
            Containers =
            [
                new V1Container
                {
                    Name = WebService.Name,
                    Image = WebService.Spec.Image.ResolvedImageReference,
                    Command = WebService.Spec.Command?.ToKubernetes(),
                    Args = WebService.Spec.Args?.ToKubernetes(),
                    Ports = BuildContainerPorts(),
                    EnvFrom =
                    [
                        new V1EnvFromSource
                        {
                            ConfigMapRef = new V1ConfigMapEnvSource
                            {
                                Name = ConfigMapName,
                            },
                        },
                    ],
                    // These entries win over the ConfigMap, so they must leave out what the user has set there.
                    Env = [.. WithTelemetryReceiver(environment)],
                    StartupProbe = WebService.Spec.Probes.Startup?.ToV1Probe(),
                    LivenessProbe = WebService.Spec.Probes.Liveness?.ToV1Probe(),
                    ReadinessProbe = WebService.Spec.Probes.Readiness?.ToV1Probe(),
                    Resources = ComputeConfiguration.ToKubernetesCompute().ToResourceRequirements(),
                    SecurityContext = RestrictedPodSecurity.Container(readOnlyRootFilesystem: false),
                },
            ],
        };
        ComputeConfiguration.ToKubernetesCompute().ApplyTo(podSpec);
        return podSpec;
    }

    private IReadOnlyList<V1EnvVar> WithTelemetryReceiver(IReadOnlyList<V1EnvVar> environment) =>
        TelemetryReceiverHost is null
            ? environment
            : new WorkloadOtlpEnvironment(TelemetryReceiverHost, PlacementIdentity.ResourceDeploymentId).AddTo(
                environment,
                WebService.Spec.Config.EnvironmentVariables);

    /// <summary>
    ///     Declares each numeric target port once per protocol. A named target port has no number to declare. The metrics
    ///     port comes first, so it keeps its own name when a port mapping uses the same port.
    /// </summary>
    private List<V1ContainerPort> BuildContainerPorts() => MetricsPort()
        .Concat(
            WebService.Spec.Config.PortMappings.Select((mapping, index) => (Name: PortName(index, mapping),
                Port: NetworkPort.TryParse(mapping.TargetPort, out var port) ? port.Value : (int?)null,
                mapping.Protocol)))
        .Where(item => item.Port is not null)
        .DistinctBy(item => (item.Port, item.Protocol))
        .Select(item => new V1ContainerPort
        {
            Name = item.Name,
            ContainerPort = item.Port!.Value,
            Protocol = item.Protocol,
        })
        .ToList();

    private IEnumerable<(string Name, int? Port, string Protocol)> MetricsPort() =>
        WebService.Spec.Metrics is { } metrics ? [(MetricsPortName, metrics.Port, "TCP")] : [];

    private static string PortName(int index, PortMapping mapping) => $"p{index}-{mapping.ServicePort}";

    /// <summary>
    ///     A service with metrics but no port mapping gets a Service with only the metrics port, because the collector finds
    ///     the pods and the path of a web service through it. The connection endpoints come from the port mappings, so other
    ///     resources still cannot connect to it. Without both there is no Service, because Kubernetes refuses one without ports.
    /// </summary>
    public V1Service? ToService() => ServicePorts() is { Count: > 0 } ports ? BuildService(ports) : null;

    private V1Service BuildService(IList<V1ServicePort> ports) => new()
    {
        ApiVersion = "v1",
        Kind = "Service",
        Metadata = new V1ObjectMeta
        {
            Name = ServiceName,
            NamespaceProperty = Namespace,
            Labels = IdentityLabels(),
            // Not on the pods, so that a new path keeps them.
            Annotations = WebService.Spec.Metrics is { } metrics
                ? _defaultAnnotations.SetItem(PoleMetadataKeys.MetricsPath, metrics.Path)
                : _defaultAnnotations,
        },
        Spec = new V1ServiceSpec
        {
            Type = "ClusterIP",
            Selector = IdentityLabels(),
            Ports = ports,
        },
    };

    private List<V1ServicePort> ServicePorts() =>
        WebService.Spec.Config.PortMappings.Count == 0 && WebService.Spec.Metrics is { } metrics
            ?
            [
                new V1ServicePort
                {
                    Name = MetricsPortName, Port = metrics.Port, TargetPort = metrics.Port, Protocol = "TCP",
                },
            ]
            : WebService.Spec
                .Config
                .PortMappings
                .Select((p, idx) => new V1ServicePort
                {
                    Name = PortName(idx, p), // recommended: names for multi-port services
                    Port = p.ServicePort,
                    TargetPort = p.TargetPort,
                    Protocol = p.Protocol,
                })
                .ToList();

    public V1Secret? ToImagePullSecret(string username = "", string password = "")
    {
        var image = WebService.Spec.Image.ResolvedImage;
        if (image?.SecretName is null)
            return null;

        // docker config json format
        var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));

        var dockerConfig = new
        {
            auths = new Dictionary<string, object>
            {
                [image.Server] = new
                {
                    username,
                    password,
                    auth,
                },
            },
        };

        var json = JsonSerializer.Serialize(dockerConfig);
        var bytes = Encoding.UTF8.GetBytes(json);

        return new V1Secret
        {
            ApiVersion = "v1",
            Kind = "Secret",
            Metadata = new V1ObjectMeta
            {
                Name = image.SecretName,
                NamespaceProperty = Namespace,
                Labels = new Dictionary<string, string>(IdentityLabels())
                {
                    ["app"] = WebService.Name,
                },
                Annotations = _defaultAnnotations,
            },
            Type = "kubernetes.io/dockerconfigjson",
            Data = new Dictionary<string, byte[]>
            {
                [".dockerconfigjson"] = bytes,
            },
        };
    }

    public V1ConfigMap ToConfigMap() => new()
    {
        ApiVersion = "v1",
        Kind = "ConfigMap",
        Metadata = new V1ObjectMeta
        {
            Name = ConfigMapName,
            NamespaceProperty = Namespace,
            Labels = IdentityLabels(),
            Annotations = _defaultAnnotations,
        },
        Data = WebService.Spec.Config.EnvironmentVariables.ToDictionary(),
    };

    public V1Ingress? ToIngress(WebServiceDeploymentMetadata? deploymentMetadata = null)
    {
        if (WebService.Lifecycle is not ActiveWebServiceLifecycle || IngressConfiguration is null)
            return null;
        var serviceName = ServiceName;
        var servicePort = GetIngressServicePort(WebService);
        var hostnames = IngressConfiguration.Hostnames;
        return new V1Ingress
        {
            ApiVersion = "networking.k8s.io/v1",
            Kind = "Ingress",
            Metadata = new V1ObjectMeta
            {
                Name = IngressName,
                NamespaceProperty = Namespace,
                Labels = IdentityLabels(),
                Annotations = BuildReleaseAnnotations(deploymentMetadata)
                    .Concat(
                        new Dictionary<string, string>
                        {
                            ["cert-manager.io/cluster-issuer"] = IngressConfiguration.ClusterIssuerName,
                        })
                    .ToDictionary(),
            },
            Spec = new V1IngressSpec
            {
                IngressClassName = IngressConfiguration.IngressClassName,
                Rules = hostnames.Select(hostname => new V1IngressRule
                    {
                        Host = hostname,
                        Http = new V1HTTPIngressRuleValue
                        {
                            Paths = new List<V1HTTPIngressPath>
                            {
                                new()
                                {
                                    Path = "/",
                                    PathType = "Prefix",
                                    Backend = new V1IngressBackend
                                    {
                                        Service = new V1IngressServiceBackend
                                        {
                                            Name = serviceName,
                                            Port = new V1ServiceBackendPort
                                            {
                                                Number = servicePort,
                                            },
                                        },
                                    },
                                },
                            },
                        },
                    })
                    .ToList(),
                Tls = new List<V1IngressTLS>
                {
                    new()
                    {
                        Hosts = hostnames.ToList(),
                        SecretName = TlsSecretName,
                    },
                },
            },
        };
    }

    public V2HorizontalPodAutoscaler? ToHorizontalPodAutoscaler(WebServiceDeploymentMetadata? deploymentMetadata = null)
    {
        if (WebService.Lifecycle is not ActiveWebServiceLifecycle || WebService.Spec.Autoscaling is not { } autoscaling)
            return null;

        if (autoscaling.Metric.Type is not ("cpu" or "memory") || autoscaling.Metric.TargetAverageUtilization < 1 ||
            autoscaling.MinReplicas < 1 || autoscaling.MaxReplicas < autoscaling.MinReplicas)
            throw new InvalidOperationException("The autoscaling policy is invalid.");

        return new V2HorizontalPodAutoscaler
        {
            ApiVersion = "autoscaling/v2",
            Kind = "HorizontalPodAutoscaler",
            Metadata = new V1ObjectMeta
            {
                Name = AutoscalerName,
                NamespaceProperty = Namespace,
                Labels = IdentityLabels(),
                Annotations = BuildReleaseAnnotations(deploymentMetadata),
            },
            Spec = new V2HorizontalPodAutoscalerSpec
            {
                ScaleTargetRef = new V2CrossVersionObjectReference
                {
                    ApiVersion = "apps/v1",
                    Kind = "Deployment",
                    Name = DeploymentName,
                },
                MinReplicas = autoscaling.MinReplicas,
                MaxReplicas = autoscaling.MaxReplicas,
                Metrics =
                [
                    new V2MetricSpec
                    {
                        Type = "Resource",
                        Resource = new V2ResourceMetricSource
                        {
                            Name = autoscaling.Metric.Type,
                            Target = new V2MetricTarget
                            {
                                Type = "Utilization",
                                AverageUtilization = autoscaling.Metric.TargetAverageUtilization,
                            },
                        },
                    },
                ],
            },
        };
    }

    /// <summary>
    ///     Everything here restarts the pods when it changes, so nothing about the release or its placement belongs here.
    /// </summary>
    private ImmutableDictionary<string, string> BuildPodTemplateAnnotations()
    {
        var annotations = _defaultAnnotations;
        if (ConfigurationHash is not null)
            annotations = annotations.SetItem(ConfigurationHashAnnotation, ConfigurationHash);
        if (WebService.RestartRevision is { } restartRevision)
            annotations = annotations.SetItem(
                RestartRevisionAnnotation,
                restartRevision.ToString(CultureInfo.InvariantCulture));
        return annotations;
    }

    private ImmutableDictionary<string, string> BuildReleaseAnnotations(
        WebServiceDeploymentMetadata? deploymentMetadata)
    {
        if (deploymentMetadata is null)
            return _defaultAnnotations;

        var annotations = _defaultAnnotations
            .SetItem(RevisionAnnotation, deploymentMetadata.Revision.ToString(CultureInfo.InvariantCulture))
            .SetItem(
                PoleMetadataKeys.DeploymentRequestedAt,
                deploymentMetadata.RequestedAtUtc.ToString("O", CultureInfo.InvariantCulture));

        switch (deploymentMetadata)
        {
            case WebServiceReleaseDeploymentMetadata release:
                annotations = annotations.SetItem(PoleMetadataKeys.ReleaseId, release.ReleaseId);
                break;
            case WebServiceResourceDeploymentMetadata deployment:
                annotations = annotations.SetItem(PoleMetadataKeys.ReleaseId, deployment.ReleaseId)
                    .SetItem(
                        PoleMetadataKeys.DeploymentGeneration,
                        deployment.DesiredGeneration.ToString(CultureInfo.InvariantCulture));
                break;
            default:
                throw new InvalidOperationException(
                    $"Unsupported web service deployment metadata '{deploymentMetadata.GetType().Name}'.");
        }

        return annotations;
    }

    private static int GetIngressServicePort(WebService webService) =>
        // Simple default: first mapping
        webService.Spec.Config.PortMappings.FirstOrDefault()?.ServicePort ??
        throw new InvalidOperationException("PortMappings is empty; cannot create Service/Ingress.");
}
