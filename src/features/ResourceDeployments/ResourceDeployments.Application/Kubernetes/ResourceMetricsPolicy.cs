// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.Core.Kubernetes;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Workloads;

namespace Pole.Features.ResourceDeployments.Application.Kubernetes;

/// <summary>The path from the telemetry collector to the metrics ports, the same for every resource type.</summary>
internal static class ResourceMetricsPolicy
{
    public const string Purpose = "telemetry-metrics";

    /// <summary>The network source of the target that names the pods of the collector.</summary>
    public const string CollectorSourceName = "telemetry/collector";

    public static ResourceIngressPolicyDefinition Definition(ResourceTypeId resourceType) => new(
        resourceType,
        Purpose,
        RequiresIngressPlacement: false,
        _ => true,
        request => ImmutableDictionary<string, string>.Empty
            .Add(PoleMetadataKeys.TenantId, request.TenantId)
            .Add(PoleMetadataKeys.RuntimeCellId, request.RuntimeCellId)
            .Add(PoleMetadataKeys.ResourceDeploymentId, request.ResourceDeploymentId),
        (_, sources) => sources.Get(CollectorSourceName),
        SourceIsOptional: true);

    public static ResourceIngressPolicyRequest Request(
        ResourceDeploymentReconciliationSnapshot deployment,
        ImmutableList<NetworkPort> ports) => new(
        deployment.TenantId,
        deployment.ResourceType,
        deployment.ResourceId,
        deployment.Id,
        deployment.RuntimeCellId,
        deployment.Placement.DeploymentTargetId,
        deployment.Placement.KubernetesNamespace,
        Purpose,
        deployment.DesiredGeneration,
        deployment.Placement.TargetWorkloadConfigurationRevision,
        [.. ports.Distinct()]);
}
