// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.ResourceDeployments.Contracts;

namespace Pole.Features.ResourceDeployments.Application.Kubernetes;

/// <summary>Names, ownership labels and revision fences shared by the policies of a resource deployment.</summary>
internal static class ResourcePolicyMetadata
{
    public const string TargetConfigurationRevisionAnnotation = PoleMetadataKeys.Prefix + "target-config-revision";
    public const string PolicyPurposeLabel = PoleMetadataKeys.Prefix + "policy-purpose";

    public static V1ObjectMeta Create(ResourcePolicyIdentity identity, string purpose) => new()
    {
        Name = $"pole-{purpose}-{identity.ResourceDeploymentId}",
        NamespaceProperty = identity.KubernetesNamespace,
        Labels = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [PoleMetadataKeys.TenantId] = identity.TenantId,
            [PoleMetadataKeys.RuntimeCellId] = identity.RuntimeCellId,
            [PoleMetadataKeys.DeploymentTargetId] = identity.DeploymentTargetId,
            [PoleMetadataKeys.ResourceId] = identity.ResourceId,
            [PoleMetadataKeys.ResourceDeploymentId] = identity.ResourceDeploymentId,
            [PolicyPurposeLabel] = purpose,
        },
        Annotations = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [PoleMetadataKeys.DeploymentGeneration] = identity.DeploymentDesiredGeneration.ToString(
                CultureInfo.InvariantCulture),
            [TargetConfigurationRevisionAnnotation] = identity.TargetWorkloadConfigurationRevision.ToString(
                CultureInfo.InvariantCulture),
        },
    };
}
