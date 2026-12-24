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
    string ResourceDeploymentId,
    string RuntimeCellId,
    string DeploymentTargetId,
    long DesiredGeneration,
    long Revision,
    DateTime RequestedAtUtc
) : WebServiceDeploymentMetadata(Revision, RequestedAtUtc)
{
    public static WebServiceResourceDeploymentMetadata Create(
        string releaseId,
        string resourceDeploymentId,
        string runtimeCellId,
        string deploymentTargetId,
        long desiredGeneration,
        long logicalRevision,
        DateTime requestedAtUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(releaseId);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceDeploymentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeCellId);
        ArgumentException.ThrowIfNullOrWhiteSpace(deploymentTargetId);
        ArgumentOutOfRangeException.ThrowIfLessThan(desiredGeneration, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(logicalRevision, 1);
        if (requestedAtUtc == default)
            throw new ArgumentException("The request time is required.", nameof(requestedAtUtc));

        return new WebServiceResourceDeploymentMetadata(
            releaseId.Trim(),
            resourceDeploymentId.Trim(),
            runtimeCellId.Trim(),
            deploymentTargetId.Trim(),
            desiredGeneration,
            logicalRevision,
            requestedAtUtc);
    }
}

/// <param name="ConfigurationHash">
///     Keyed hash of the values that the pod loads by reference, so a new value restarts it. Null without such values.
/// </param>
public readonly record struct WebServiceInKubernetes(
    WebService WebService,
    string Namespace,
    ResourceDeploymentIngressConfiguration? IngressConfiguration,
    ResourceDeploymentComputeConfiguration ComputeConfiguration,
    int FixedReplicas,
    WorkloadIdentityLabels PlacementIdentity,
    string? ConfigurationHash
)
{
    private readonly ImmutableDictionary<string, string> _defaultAnnotations = new Dictionary<string, string>
    {
        { "app.kubernetes.io/managed-by", "pole-server" },
        { "pole.server/webServiceId", WebService.Id },
    }.ToImmutableDictionary();

    public ImmutableList<V1EnvVar> ResolvedEnvironment { get; init; } = [];

    public string ConfigMapName => BuildConfigMapName(WebService.Name);
    public string IngressName => BuildIngressName(WebService.Name);
    public string ServiceName => BuildServiceName(WebService.Name);
    public string DeploymentName => BuildDeploymentName(WebService.Name);
    public string TlsSecretName => BuildTlsSecretName(WebService.Name);
    public string ServiceMonitorName => BuildServiceMonitorName(WebService.Name);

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
            ConfigurationHash: null);
    }

    private Dictionary<string, string> IdentityLabels() => PlacementIdentity.ToDictionary();
    public static string BuildConfigMapName(string webServiceName) => $"{webServiceName}-config";
    public static string BuildIngressName(string webServiceName) => $"{webServiceName}-ing";
    public static string BuildServiceName(string webServiceName) => $"{webServiceName}-svc";
    public static string BuildDeploymentName(string webServiceName) => webServiceName;
    public static string BuildTlsSecretName(string webServiceName) => $"{webServiceName}-tls";
    public static string BuildServiceMonitorName(string webServiceName) => $"{webServiceName}-sm";

    public V1Deployment ToDeployment(WebServiceDeploymentMetadata? deploymentMetadata = null) => new()
    {
        ApiVersion = "apps/v1",
        Kind = "Deployment",
        Metadata = new V1ObjectMeta
        {
            Name = WebService.Name,
            NamespaceProperty = Namespace,
            Labels = IdentityLabels(),
            Annotations = BuildReleaseAnnotations(deploymentMetadata),
        },
        Spec = new V1DeploymentSpec
        {
            Replicas = WebService.Spec.Autoscaling?.MinReplicas ?? FixedReplicas,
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
        // Non-root images can still listen on ports below 1024, regardless of the container runtime's default.
        var podSecurity = RestrictedPodSecurity.Pod();
        podSecurity.Sysctls = [new V1Sysctl { Name = "net.ipv4.ip_unprivileged_port_start", Value = "0" }];
        var podSpec = new V1PodSpec
        {
            AutomountServiceAccountToken = false,
            SecurityContext = podSecurity,
            ImagePullSecrets = image.SecretName is null
                ? null
                : [new V1LocalObjectReference { Name = image.SecretName }],
            Containers =
            [
                new V1Container
                {
                    Name = WebService.Name,
                    Image = WebService.Spec.Image.ResolvedImageReference,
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
                    Env = ResolvedEnvironment.ToList(),
                    StartupProbe = WebService.Spec.Probes.Startup.ToV1Probe(),
                    LivenessProbe = WebService.Spec.Probes.Liveness.ToV1Probe(),
                    ReadinessProbe = WebService.Spec.Probes.Readiness.ToV1Probe(),
                    Resources = ComputeConfiguration.ToKubernetesCompute().ToResourceRequirements(),
                    SecurityContext = RestrictedPodSecurity.Container(readOnlyRootFilesystem: false),
                },
            ],
        };
        ComputeConfiguration.ToKubernetesCompute().ApplyTo(podSpec);
        return podSpec;
    }

    /// <summary>
    ///     Declares each numeric target port once per protocol. A named target port has no number to declare.
    /// </summary>
    private List<V1ContainerPort> BuildContainerPorts() => WebService.Spec
        .Config
        .PortMappings
        .Select((mapping, index) => (
            Name: PortName(index, mapping),
            Port: NetworkPort.TryParse(mapping.TargetPort, out var port) ? port.Value : (int?)null,
            mapping.Protocol))
        .Where(item => item.Port is not null)
        .DistinctBy(item => (item.Port, item.Protocol))
        .Select(item => new V1ContainerPort
        {
            Name = item.Name,
            ContainerPort = item.Port!.Value,
            Protocol = item.Protocol,
        })
        .ToList();

    private static string PortName(int index, PortMapping mapping) => $"p{index}-{mapping.ServicePort}";

    public V1Service ToService() => new()
    {
        ApiVersion = "v1",
        Kind = "Service",
        Metadata = new V1ObjectMeta
        {
            Name = ServiceName,
            NamespaceProperty = Namespace,
            Labels = IdentityLabels(),
            Annotations = _defaultAnnotations,
        },
        Spec = new V1ServiceSpec
        {
            Type = "ClusterIP",
            Selector = IdentityLabels(),
            Ports = WebService.Spec
                .Config
                .PortMappings
                .Select((p, idx) => new V1ServicePort
                {
                    Name = PortName(idx, p), // recommended: names for multi-port services
                    Port = p.ServicePort,
                    TargetPort = p.TargetPort,
                    Protocol = p.Protocol,
                })
                .ToList(),
        },
    };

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
                Labels = new Dictionary<string, string>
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

    public static string BuildAutoscalerName(string webServiceName) => $"{webServiceName}-hpa";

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

    public object ToServiceMonitor() => new
    {
        apiVersion = "monitoring.coreos.com/v1",
        kind = "ServiceMonitor",
        metadata = new
        {
            name = ServiceMonitorName,
            labels = IdentityLabels(),
            annotations = _defaultAnnotations,
            @namespace = Namespace,
        },
        spec = new
        {
            selector = new
            {
                matchLabels = IdentityLabels(),
            },
            namespaceSelector = new
            {
                matchNames = new[] { Namespace },
            },
            endpoints = new[]
            {
                new
                {
                    port = GetServicePortName(WebService, 0),
                    path = "/metrics",
                    interval = "30s",
                    scrapeTimeout = "10s",
                },
            },
        },
    };

    /// <summary>
    ///     Everything here restarts the pods when it changes, so nothing about the release or its placement belongs here.
    /// </summary>
    private ImmutableDictionary<string, string> BuildPodTemplateAnnotations()
    {
        var annotations = _defaultAnnotations;
        if (ConfigurationHash is not null)
            annotations = annotations.SetItem("pole.server/configurationHash", ConfigurationHash);
        if (WebService.RestartRevision is { } restartRevision)
            annotations = annotations.SetItem(
                "pole.server/restartRevision",
                restartRevision.ToString(CultureInfo.InvariantCulture));
        return annotations;
    }

    private ImmutableDictionary<string, string> BuildReleaseAnnotations(
        WebServiceDeploymentMetadata? deploymentMetadata)
    {
        if (deploymentMetadata is null)
            return _defaultAnnotations;

        var annotations = _defaultAnnotations
            .SetItem("pole.server/revision", deploymentMetadata.Revision.ToString(CultureInfo.InvariantCulture))
            .SetItem(
                "pole.server/deploymentRequestedAt",
                deploymentMetadata.RequestedAtUtc.ToString("O", CultureInfo.InvariantCulture));

        switch (deploymentMetadata)
        {
            case WebServiceReleaseDeploymentMetadata release:
                annotations = annotations.SetItem("pole.server/releaseId", release.ReleaseId);
                break;
            case WebServiceResourceDeploymentMetadata deployment:
                annotations = annotations.SetItem("pole.server/releaseId", deployment.ReleaseId)
                    .SetItem("pole.server/resourceDeploymentId", deployment.ResourceDeploymentId)
                    .SetItem("pole.server/runtimeCellId", deployment.RuntimeCellId)
                    .SetItem("pole.server/deploymentTargetId", deployment.DeploymentTargetId)
                    .SetItem(
                        "pole.server/deploymentGeneration",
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

    private static string GetServicePortName(WebService webService, int index)
    {
        var portMapping = webService.Spec.Config.PortMappings.ElementAtOrDefault(index) ??
            throw new InvalidOperationException("PortMappings is empty; cannot create Service resources.");
        return PortName(index, portMapping);
    }
}
