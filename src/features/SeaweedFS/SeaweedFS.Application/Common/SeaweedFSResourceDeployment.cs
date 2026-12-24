// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.SeaweedFS.Domain;

namespace Pole.Features.SeaweedFS.Application.Common;

public static class SeaweedFSResourceDeployment
{
    public const string KubernetesResourceTypeLabel = "SeaweedFS";

    /// <summary>The repository declaration kind that owns an instance.</summary>
    public const string GitOpsKind = "SeaweedFSService";

    public static ResourceTypeId ResourceType { get; } = ResourceTypeId.Create("pole/seaweedfs");

    public static int Replicas(SeaweedFSMode mode) => mode == SeaweedFSMode.Replicated ? 3 : 1;
}

internal static class ComputeProfileResourceDeploymentMappings
{
    public static ResourceDeploymentComputeConfiguration
        ToResourceDeploymentConfiguration(this ResolvedComputeProfile compute) => new(
        compute.ComputeProfileId,
        compute.DeploymentTargetId,
        compute.DisplayName,
        new ResourceDeploymentComputeResourceValues(compute.Requests.CpuMillis, compute.Requests.MemoryMi),
        new ResourceDeploymentComputeResourceValues(compute.Limits.CpuMillis, compute.Limits.MemoryMi),
        compute.Architecture,
        compute.ExtendedResources
            .Select(resource => new ResourceDeploymentExtendedResource(resource.Name, resource.Quantity))
            .ToImmutableList(),
        compute.NodeSelector
            .Select(selector => new ResourceDeploymentNodeSelector(selector.Key, selector.Value))
            .ToImmutableList(),
        compute.RequiredNodeAffinity.Select(ToResourceDeployment).ToImmutableList(),
        compute.PreferredNodeAffinity
            .Select(term => new ResourceDeploymentPreferredNodeAffinityTerm(
                term.Weight,
                ToResourceDeployment(term.Term)))
            .ToImmutableList(),
        compute.Tolerations
            .Select(toleration => new ResourceDeploymentToleration(
                toleration.Key,
                toleration.Operator,
                toleration.Value,
                toleration.Effect,
                toleration.TolerationSeconds))
            .ToImmutableList(),
        compute.RuntimeClassName);

    private static ResourceDeploymentNodeAffinityTerm ToResourceDeployment(ComputeNodeAffinityTermValue term) => new(
        term.Expressions
            .Select(expression => new ResourceDeploymentNodeAffinityExpression(
                expression.Key,
                expression.Operator,
                expression.Values))
            .ToImmutableList());
}
