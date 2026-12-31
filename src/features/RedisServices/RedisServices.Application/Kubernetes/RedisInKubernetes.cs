// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Globalization;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.StorageProfiles.Contracts;

namespace Pole.Features.RedisServices.Application.Kubernetes;

public sealed record RedisResourceDeploymentMetadata(
    long DesiredGeneration,
    DateTime RequestedAtUtc
)
{
    public static RedisResourceDeploymentMetadata Create(long desiredGeneration, DateTime requestedAtUtc)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(desiredGeneration, 1);
        if (requestedAtUtc == default)
            throw new ArgumentException("The request time is required.", nameof(requestedAtUtc));

        return new RedisResourceDeploymentMetadata(desiredGeneration, requestedAtUtc);
    }

    public IReadOnlyDictionary<string, string> ToAnnotations() => new Dictionary<string, string>
    {
        [PoleMetadataKeys.DeploymentGeneration] = DesiredGeneration.ToString(CultureInfo.InvariantCulture),
        [PoleMetadataKeys.DeploymentRequestedAt] = RequestedAtUtc.ToUniversalTime()
            .ToString("O", CultureInfo.InvariantCulture),
    };
}

/// <param name="NetworkPolicyWaitImage">Null when the pod need not wait for its network policy.</param>
public readonly record struct RedisInKubernetes(
    Redis Redis,
    string Namespace,
    ResourceDeploymentStorageConfiguration StorageConfiguration,
    ResourceDeploymentComputeConfiguration ComputeConfiguration,
    WorkloadIdentityLabels PlacementIdentity,
    string? NetworkPolicyWaitImage
)
{
    // The redis user and group of the official Alpine image.
    private const long RedisUserId = 999;
    private const long RedisGroupId = 1000;
    private const string VolumeName = "redis-data";

    public string StatefulSetName => BuildStatefulSetName(Redis.Name);
    public string ServiceName => BuildServiceName(Redis.Name);

    /// <summary>The only pod. Kubernetes derives this name.</summary>
    public string PodName => $"{StatefulSetName}-0";

    /// <summary>The claim of the only pod. Kubernetes derives this name and uses an existing claim that has it.</summary>
    public string VolumeClaimName => $"{VolumeName}-{PodName}";

    public string ClusterLocalHost => $"{ServiceName}.{Namespace}.svc.cluster.local";

    private ImmutableDictionary<string, string> DefaultAnnotations =>
        new Dictionary<string, string>
        {
            { "app.kubernetes.io/managed-by", "pole-server" },
            { PoleMetadataKeys.ResourceName, Redis.Name },
            { PoleMetadataKeys.ResourceType, RedisResourceDeployment.ResourceType.Value },
        }.ToImmutableDictionary();

    public static RedisInKubernetes Create(
        Redis redis,
        string kubernetesNamespace,
        ResourceDeploymentStorageConfiguration storageConfiguration,
        ResourceDeploymentComputeConfiguration computeConfiguration,
        WorkloadIdentityLabels placementIdentity)
    {
        ArgumentNullException.ThrowIfNull(redis);
        ArgumentException.ThrowIfNullOrWhiteSpace(kubernetesNamespace);
        ArgumentNullException.ThrowIfNull(storageConfiguration);
        ArgumentNullException.ThrowIfNull(computeConfiguration);

        return new RedisInKubernetes(
            redis,
            kubernetesNamespace.Trim(),
            storageConfiguration,
            computeConfiguration,
            placementIdentity,
            NetworkPolicyWaitImage: null);
    }

    // Names are unique per kind, so the prefix keeps other kinds with the same name away from these objects.
    public static string BuildStatefulSetName(string redisName) => $"redis-{redisName}";
    public static string BuildServiceName(string redisName) => $"{BuildStatefulSetName(redisName)}-svc";

    public V1StatefulSet ToStatefulSet(RedisResourceDeploymentMetadata? deploymentMetadata = null)
    {
        EnsureRuntimeActive();
        return new V1StatefulSet
        {
            ApiVersion = "apps/v1",
            Kind = "StatefulSet",
            Metadata = new V1ObjectMeta
            {
                Name = StatefulSetName,
                NamespaceProperty = Namespace,
                Labels = new Dictionary<string, string>(BuildLabels()),
                Annotations = BuildReleaseAnnotations(deploymentMetadata),
            },
            Spec = new V1StatefulSetSpec
            {
                ServiceName = ServiceName,
                Replicas = 1,
                PersistentVolumeClaimRetentionPolicy = new V1StatefulSetPersistentVolumeClaimRetentionPolicy
                {
                    WhenDeleted = "Delete",
                    WhenScaled = "Retain",
                },
                Selector = new V1LabelSelector
                {
                    MatchLabels = new Dictionary<string, string>
                    {
                        { PoleMetadataKeys.ResourceId, Redis.Id },
                    },
                },
                Template = new V1PodTemplateSpec
                {
                    Metadata = new V1ObjectMeta
                    {
                        Labels = new Dictionary<string, string>(BuildLabels()),
                        // Everything here restarts the pod when it changes, so nothing about the release belongs here.
                        Annotations = DefaultAnnotations,
                    },
                    Spec = BuildPodSpec(),
                },
                VolumeClaimTemplates = new List<V1PersistentVolumeClaim>
                {
                    new()
                    {
                        Metadata = new V1ObjectMeta
                        {
                            Name = VolumeName,
                            Labels = new Dictionary<string, string>(BuildLabels()),
                            Annotations = DefaultAnnotations,
                        },
                        Spec = new V1PersistentVolumeClaimSpec
                        {
                            AccessModes = new List<string> { "ReadWriteOnce" },
                            StorageClassName = StorageConfiguration.StorageClassName,
                            Resources = new V1VolumeResourceRequirements
                            {
                                Requests = new Dictionary<string, ResourceQuantity>
                                {
                                    ["storage"] = new($"{Redis.Spec.Storage.SizeGb}Gi"),
                                },
                            },
                        },
                    },
                },
            },
        };
    }

    public V1Service ToService()
    {
        EnsureRuntimeActive();
        return new V1Service
        {
            ApiVersion = "v1",
            Kind = "Service",
            Metadata = new V1ObjectMeta
            {
                Name = ServiceName,
                NamespaceProperty = Namespace,
                Labels = new Dictionary<string, string>(BuildLabels()),
                Annotations = DefaultAnnotations,
            },
            Spec = new V1ServiceSpec
            {
                Type = "ClusterIP",
                ClusterIP = "None", // Headless service for StatefulSet
                Selector = new Dictionary<string, string>
                {
                    { PoleMetadataKeys.ResourceId, Redis.Id },
                },
                Ports = new List<V1ServicePort>
                {
                    new()
                    {
                        Name = "redis",
                        Port = 6379,
                        TargetPort = 6379,
                        Protocol = "TCP",
                    },
                },
            },
        };
    }

    internal void EnsureRuntimeActive()
    {
        if (Redis.Lifecycle is not ActiveRedisLifecycle)
            throw new InvalidOperationException("Redis runtime objects require an activated resource.");
    }

    private Dictionary<string, string> BuildReleaseAnnotations(RedisResourceDeploymentMetadata? deploymentMetadata)
    {
        var annotations = new Dictionary<string, string>(DefaultAnnotations);
        if (deploymentMetadata is null)
            return annotations;

        foreach (var (key, value) in deploymentMetadata.ToAnnotations())
            annotations[key] = value;
        return annotations;
    }

    private Dictionary<string, string> BuildLabels() => PlacementIdentity.ToDictionary();

    private V1PodSpec BuildPodSpec()
    {
        var podSpec = new V1PodSpec
        {
            AutomountServiceAccountToken = false,
            // A Service with the name kubernetes would replace the address of the API server, which the wait reads.
            EnableServiceLinks = false,
            SecurityContext = RestrictedPodSecurity.Pod(RedisUserId, RedisGroupId),
            InitContainers = NetworkPolicyWait.ForWorkload(NetworkPolicyWaitImage),
            Containers =
            [
                new V1Container
                {
                    Name = RedisResourceDeployment.ContainerName,
                    Image = "redis:8-alpine",
                    Ports =
                    [
                        new V1ContainerPort
                        {
                            ContainerPort = 6379,
                            Name = "redis",
                        },
                    ],
                    VolumeMounts =
                    [
                        new V1VolumeMount
                        {
                            Name = VolumeName,
                            MountPath = "/data",
                        },
                    ],
                    Resources = ComputeConfiguration.ToKubernetesCompute().ToResourceRequirements(),
                    SecurityContext = RestrictedPodSecurity.Container(readOnlyRootFilesystem: true),
                },
                BuildMetricsExporter(),
            ],
        };
        ComputeConfiguration.ToKubernetesCompute().ApplyTo(podSpec);
        return podSpec;
    }

    /// <summary>
    ///     It has no readiness probe, because Redis must serve while its metrics are unavailable. A crashing exporter still
    ///     makes the pod not ready: Kubernetes requires every container to run.
    /// </summary>
    private static V1Container BuildMetricsExporter() => new()
    {
        Name = RedisMetricsExporter.ContainerName,
        Image = RedisMetricsExporter.Image,
        Args =
        [
            "--redis.addr=redis://localhost:6379",
            $"--web.listen-address=:{RedisMetricsExporter.Port}",
            $"--web.telemetry-path={RedisMetricsExporter.Path}",
            // This endpoint would connect to any address that its caller names.
            "--disable-scrape-endpoint",
        ],
        Ports =
        [
            new V1ContainerPort
            {
                ContainerPort = RedisMetricsExporter.Port,
                Name = RedisMetricsExporter.PortName,
            },
        ],
        Resources = new V1ResourceRequirements
        {
            Requests = new Dictionary<string, ResourceQuantity>
            {
                ["cpu"] = new($"{RedisMetricsExporter.RequestedCpuMillis}m"),
                ["memory"] = new($"{RedisMetricsExporter.RequestedMemoryMi}Mi"),
            },
            Limits = new Dictionary<string, ResourceQuantity>
            {
                ["cpu"] = new($"{RedisMetricsExporter.CpuLimitMillis}m"),
                ["memory"] = new($"{RedisMetricsExporter.MemoryLimitMi}Mi"),
            },
        },
        SecurityContext = RestrictedPodSecurity.Container(readOnlyRootFilesystem: true),
    };
}
