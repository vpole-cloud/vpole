// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using k8s.Models;
using Pole.Features.ResourceDeployments.Contracts;

namespace Pole.Features.ResourceDeployments.Application.Kubernetes;

/// <summary>Names, ownership labels and revision fences shared by the policies of a resource deployment.</summary>
internal static class ResourcePolicyMetadata
{
    public const string DeploymentGenerationAnnotation = "vpole.cloud/deployment-generation";
    public const string TargetConfigurationRevisionAnnotation = "vpole.cloud/target-config-revision";
    public const string PolicyPurposeLabel = "vpole.cloud/policy-purpose";

    public static V1ObjectMeta Create(ResourcePolicyIdentity identity, string purpose) => new()
    {
        Name = $"pole-{purpose}-{identity.ResourceDeploymentId}",
        NamespaceProperty = identity.KubernetesNamespace,
        Labels = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["vpole.cloud/tenant-id"] = identity.TenantId,
            ["vpole.cloud/runtime-cell-id"] = identity.RuntimeCellId,
            ["vpole.cloud/deployment-target-id"] = identity.DeploymentTargetId,
            ["vpole.cloud/resource-id"] = identity.ResourceId,
            ["vpole.cloud/resource-deployment-id"] = identity.ResourceDeploymentId,
            [PolicyPurposeLabel] = purpose,
        },
        Annotations = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [DeploymentGenerationAnnotation] = identity.DeploymentDesiredGeneration.ToString(
                CultureInfo.InvariantCulture),
            [TargetConfigurationRevisionAnnotation] = identity.TargetWorkloadConfigurationRevision.ToString(
                CultureInfo.InvariantCulture),
        },
    };
}
