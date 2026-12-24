// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using k8s.Models;
using Pole.Features.ResourceDeployments.Contracts;

namespace Pole.Features.ResourceDeployments.Application.Kubernetes;

/// <summary>Names, ownership labels and revision fences shared by the policies of a resource deployment.</summary>
internal static class ResourcePolicyMetadata
{
    public const string DeploymentGenerationAnnotation = "pole.io/deployment-generation";
    public const string TargetConfigurationRevisionAnnotation = "pole.io/target-config-revision";
    public const string PolicyPurposeLabel = "pole.io/policy-purpose";

    public static V1ObjectMeta Create(ResourcePolicyIdentity identity, string purpose) => new()
    {
        Name = $"pole-{purpose}-{identity.ResourceDeploymentId}",
        NamespaceProperty = identity.KubernetesNamespace,
        Labels = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["pole.io/tenant-id"] = identity.TenantId,
            ["pole.io/runtime-cell-id"] = identity.RuntimeCellId,
            ["pole.io/deployment-target-id"] = identity.DeploymentTargetId,
            ["pole.io/resource-id"] = identity.ResourceId,
            ["pole.io/resource-deployment-id"] = identity.ResourceDeploymentId,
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
