// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Core.Kubernetes;

/// <summary>Immutable authorization identity shared by pod, Service and policy selectors.</summary>
public sealed record WorkloadIdentityLabels(
    string TenantId,
    string ResourceGroupId,
    string IsolationScopeId,
    string RuntimeCellId,
    string DeploymentTargetId,
    string ResourceType,
    string ResourceId,
    string ResourceDeploymentId
)
{
    public Dictionary<string, string> ToDictionary() => new(StringComparer.Ordinal)
    {
        [PoleMetadataKeys.TenantId] = TenantId,
        [PoleMetadataKeys.ResourceGroupId] = ResourceGroupId,
        [PoleMetadataKeys.IsolationScopeId] = IsolationScopeId,
        [PoleMetadataKeys.RuntimeCellId] = RuntimeCellId,
        [PoleMetadataKeys.DeploymentTargetId] = DeploymentTargetId,
        [PoleMetadataKeys.ResourceType] = ResourceType,
        [PoleMetadataKeys.ResourceId] = ResourceId,
        [PoleMetadataKeys.ResourceDeploymentId] = ResourceDeploymentId,
    };
}
