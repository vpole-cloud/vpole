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
        ["vpole.cloud/tenant-id"] = TenantId,
        ["vpole.cloud/resource-group-id"] = ResourceGroupId,
        ["vpole.cloud/isolation-scope-id"] = IsolationScopeId,
        ["vpole.cloud/runtime-cell-id"] = RuntimeCellId,
        ["vpole.cloud/deployment-target-id"] = DeploymentTargetId,
        ["vpole.cloud/resource-type"] = ResourceType,
        ["vpole.cloud/resource-id"] = ResourceId,
        ["vpole.cloud/resource-deployment-id"] = ResourceDeploymentId,
    };
}
