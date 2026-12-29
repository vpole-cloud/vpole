// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Domain;
using Pole.Features.Functions.Runtime.Security;
using Pole.Functions.Protocol;

namespace Pole.Features.Functions.Runtime.Kubernetes;

public readonly record struct FunctionRevisionInKubernetes(
    FunctionApp App,
    FunctionRevision Revision,
    FunctionResourcePlacement Placement
)
{
    public const int AgentPort = 8080;
    public const string AppIdLabel = PoleMetadataKeys.Prefix + "function-app-id";
    public const string RevisionLabel = PoleMetadataKeys.Prefix + "function-revision";
    public const string RevisionIdLabel = PoleMetadataKeys.Prefix + "function-revision-id";
    public const string ScaleGenerationAnnotation = PoleMetadataKeys.Prefix + "function-scale-generation";

    public string Namespace => Placement.KubernetesNamespace;
    public string ResourceName => BuildResourceName(App.Id, Revision.RevisionNumber);
    public string DeploymentName => ResourceName;
    public string ServiceName => $"{ResourceName}-agent";
    public string PodSelector => string.Join(',', SelectorLabels().Select(pair => $"{pair.Key}={pair.Value}"));

    public static string BuildResourceName(string functionAppId, int revisionNumber)
    {
        var id = new string(functionAppId.ToLowerInvariant().Where(char.IsLetterOrDigit).Take(24).ToArray());
        if (id.Length == 0)
            throw new ArgumentException(
                "Function App id must contain an alphanumeric character.",
                nameof(functionAppId));
        return $"fn-{id}-r{revisionNumber.ToString(CultureInfo.InvariantCulture)}";
    }

    public V1Deployment ToDeployment(
        FunctionAgentTrustBundle? trustBundle = null,
        IReadOnlyDictionary<string, FunctionSecretProjection>? secretProjections = null,
        string? telemetryReceiverHost = null,
        string? networkPolicyWaitImage = null)
    {
        var selectorLabels = SelectorLabels();
        var labels = Labels();
        var container = new V1Container
        {
            Name = FunctionResourceDeployment.ContainerName,
            Image = Revision.Spec.Image.Reference,
            ImagePullPolicy = Revision.Spec.Image.Digest is null ? "IfNotPresent" : "Always",
            Ports =
            [
                new V1ContainerPort
                {
                    ContainerPort = AgentPort,
                    Name = "agent",
                    Protocol = "TCP",
                },
            ],
            Env = BuildEnvironment(trustBundle, secretProjections, telemetryReceiverHost),
            Resources = new V1ResourceRequirements
            {
                Requests = new Dictionary<string, ResourceQuantity>
                {
                    ["cpu"] = new($"{Revision.Spec.Resources.Requests.CpuMillis}m"),
                    ["memory"] = new($"{Revision.Spec.Resources.Requests.MemoryMi}Mi"),
                },
                Limits = new Dictionary<string, ResourceQuantity>
                {
                    ["cpu"] = new($"{Revision.Spec.Resources.Limits.CpuMillis}m"),
                    ["memory"] = new($"{Revision.Spec.Resources.Limits.MemoryMi}Mi"),
                },
            },
            StartupProbe = HttpProbe(PoleFunctionProtocol.LivenessPath, failureThreshold: 30),
            LivenessProbe = HttpProbe(PoleFunctionProtocol.LivenessPath, failureThreshold: 3),
            ReadinessProbe = HttpProbe(PoleFunctionProtocol.ReadinessPath, failureThreshold: 3),
            SecurityContext = new V1SecurityContext
            {
                AllowPrivilegeEscalation = false,
                ReadOnlyRootFilesystem = true,
                RunAsNonRoot = true,
                Capabilities = new V1Capabilities { Drop = ["ALL"] },
            },
            VolumeMounts = [new V1VolumeMount { Name = "tmp", MountPath = "/tmp" }],
        };

        return new V1Deployment
        {
            ApiVersion = "apps/v1",
            Kind = "Deployment",
            Metadata = DeploymentMetadata(DeploymentName, labels),
            Spec = new V1DeploymentSpec
            {
                Replicas = 0,
                RevisionHistoryLimit = 1,
                Selector = new V1LabelSelector { MatchLabels = selectorLabels },
                Strategy = new V1DeploymentStrategy { Type = "Recreate" },
                Template = new V1PodTemplateSpec
                {
                    Metadata = new V1ObjectMeta { Labels = labels },
                    Spec = new V1PodSpec
                    {
                        AutomountServiceAccountToken = false,
                        EnableServiceLinks = false,
                        TerminationGracePeriodSeconds = 30,
                        SecurityContext = new V1PodSecurityContext
                        {
                            RunAsNonRoot = true,
                            SeccompProfile = new V1SeccompProfile { Type = "RuntimeDefault" },
                        },
                        ImagePullSecrets = Revision.Spec.Image.PullSecretName is null
                            ? null
                            : [new V1LocalObjectReference { Name = Revision.Spec.Image.PullSecretName }],
                        InitContainers = NetworkPolicyWait.ForWorkload(networkPolicyWaitImage),
                        Containers = [container],
                        Volumes =
                        [
                            new V1Volume
                            {
                                Name = "tmp",
                                EmptyDir = new V1EmptyDirVolumeSource(),
                            },
                        ],
                    },
                },
            },
        };
    }

    public V1Service ToService() => new()
    {
        ApiVersion = "v1",
        Kind = "Service",
        Metadata = Metadata(ServiceName, Labels()),
        Spec = new V1ServiceSpec
        {
            Type = "ClusterIP",
            Selector = SelectorLabels(),
            PublishNotReadyAddresses = false,
            Ports =
            [
                new V1ServicePort
                {
                    Port = AgentPort,
                    Name = "agent",
                    Protocol = "TCP",
                    TargetPort = AgentPort,
                },
            ],
        },
    };

    private List<V1EnvVar> BuildEnvironment(
        FunctionAgentTrustBundle? trustBundle,
        IReadOnlyDictionary<string, FunctionSecretProjection>? secretProjections,
        string? telemetryReceiverHost)
    {
        var environment = Revision.Spec
            .Configuration
            .EnvironmentVariables
            .Select(pair => Env(pair.Key, pair.Value))
            .ToList();
        if (Revision.Spec.Configuration.SecretReferences.Keys.Any(key =>
                secretProjections is null || !secretProjections.ContainsKey(key)))
            throw new InvalidOperationException(
                "Function Secret projections must be resolved before manifest creation.");

        environment.AddRange(
            Revision.Spec.Configuration.SecretReferences.Select(pair => new V1EnvVar
            {
                Name = pair.Key,
                ValueFrom = new V1EnvVarSource
                {
                    SecretKeyRef = new V1SecretKeySelector
                    {
                        Name = secretProjections![pair.Key].KubernetesName,
                        Key = secretProjections[pair.Key].ProjectedKey,
                    },
                },
            }));
        environment.AddRange(
            new WorkloadTelemetryIdentity(
                App.Name,
                App.TenantId,
                App.ResourceGroupId,
                App.Id,
                Placement.ResourceDeploymentId).ToEnvironment(
                Revision.Spec.Configuration.EnvironmentVariables,
                Revision.Spec.Configuration.SecretReferences.Keys));
        if (telemetryReceiverHost is not null)
            environment =
            [
                .. new WorkloadOtlpEnvironment(telemetryReceiverHost, Placement.ResourceDeploymentId).AddTo(
                    environment,
                    new Dictionary<string, string>()),
            ];
        environment.AddRange(
        [
            Env("ASPNETCORE_URLS", $"http://+:{AgentPort}"),
            Env("DOTNET_EnableDiagnostics", "0"),
            Env("PoleFunctions__FunctionAppId", App.Id),
            Env("PoleFunctions__RevisionId", Revision.Id),
            Env("PoleFunctions__TenantId", App.TenantId),
            Env(
                "PoleFunctions__MaxConcurrencyPerInstance",
                Revision.Spec.Scaling.MaxConcurrencyPerInstance.ToString(CultureInfo.InvariantCulture)),
            Env(
                "PoleFunctions__DefaultHandlerConcurrencyPerInstance",
                Revision.Spec.Scaling.MaxConcurrencyPerInstance.ToString(CultureInfo.InvariantCulture)),
        ]);
        environment.AddRange(
            Revision.Spec.Handlers.Select(handler => Env(
                $"PoleFunctions__HandlerConcurrencyPerInstance__{handler.Name}",
                handler.MaxConcurrencyPerInstance.ToString(CultureInfo.InvariantCulture))));
        if (trustBundle is not null)
        {
            environment.Add(Env("PoleFunctions__AgentAuthentication__Issuer", trustBundle.Issuer));
            environment.Add(Env("PoleFunctions__AgentAuthentication__Audience", trustBundle.Audience));
            environment.Add(
                new V1EnvVar
                {
                    Name = "PoleFunctions__AgentAuthentication__TargetUid",
                    ValueFrom = new V1EnvVarSource
                    {
                        FieldRef = new V1ObjectFieldSelector { FieldPath = "metadata.uid" },
                    },
                });
            for (var index = 0; index < trustBundle.TrustedKeys.Count; index++)
            {
                var key = trustBundle.TrustedKeys[index];
                environment.Add(Env($"PoleFunctions__AgentAuthentication__TrustedKeys__{index}__KeyId", key.KeyId));
                environment.Add(
                    Env(
                        $"PoleFunctions__AgentAuthentication__TrustedKeys__{index}__SubjectPublicKeyInfoBase64",
                        key.SubjectPublicKeyInfoBase64));
            }
        }

        return environment;
    }

    private static V1EnvVar Env(string name, string value) => new() { Name = name, Value = value };

    private V1ObjectMeta Metadata(string name, IDictionary<string, string> labels) => new()
    {
        Name = name,
        NamespaceProperty = Namespace,
        Labels = labels,
        Annotations = new Dictionary<string, string>
        {
            ["app.kubernetes.io/managed-by"] = "pole-server",
        },
    };

    private V1ObjectMeta DeploymentMetadata(string name, IDictionary<string, string> labels)
    {
        var metadata = Metadata(name, labels);
        metadata.Annotations![ScaleGenerationAnnotation] = "0";
        return metadata;
    }

    private WorkloadIdentityLabels PlacementIdentity =>
        new(
            App.TenantId,
            App.ResourceGroupId,
            Placement.IsolationScopeId,
            Placement.RuntimeCellId,
            Placement.DeploymentTargetId,
            "function-app",
            App.Id,
            Placement.ResourceDeploymentId);

    private Dictionary<string, string> Labels() => new(PlacementIdentity.ToDictionary(), StringComparer.Ordinal)
    {
        ["app.kubernetes.io/name"] = "pole-function",
        ["app.kubernetes.io/instance"] = ResourceName,
        [AppIdLabel] = App.Id,
        [RevisionLabel] = Revision.RevisionNumber.ToString(CultureInfo.InvariantCulture),
        [RevisionIdLabel] = Revision.Id,
    };

    private Dictionary<string, string> SelectorLabels() => new()
    {
        [AppIdLabel] = App.Id,
        [RevisionIdLabel] = Revision.Id,
    };

    private static V1Probe HttpProbe(string path, int failureThreshold) => new()
    {
        HttpGet = new V1HTTPGetAction { Path = path, Port = AgentPort, Scheme = "HTTP" },
        PeriodSeconds = 2,
        TimeoutSeconds = 1,
        FailureThreshold = failureThreshold,
        SuccessThreshold = 1,
    };
}

public sealed record FunctionSecretProjection(
    string KubernetesName,
    string ProjectedKey
);
