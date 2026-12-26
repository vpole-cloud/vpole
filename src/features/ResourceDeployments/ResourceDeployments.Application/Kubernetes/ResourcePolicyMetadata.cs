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
        Name = Name(identity, purpose),
        NamespaceProperty = identity.KubernetesNamespace,
        Labels = new Dictionary<string, string>(OwnerLabels(identity), StringComparer.Ordinal)
        {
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

    /// <summary>
    ///     Selects the policies of exactly this deployment. Policies of connections and Private Access have no purpose.
    /// </summary>
    public static string Selector(ResourcePolicyIdentity identity) => string.Join(
        ',',
        OwnerLabels(identity).Select(label => $"{label.Key}={label.Value}").Append(PolicyPurposeLabel));

    /// <summary>Whether the policy has the name that belongs to its purpose.</summary>
    public static bool HasOwnName(V1NetworkPolicy policy, ResourcePolicyIdentity identity) =>
        policy.Metadata.Name == Name(identity, policy.Metadata.Labels[PolicyPurposeLabel]);

    public static bool IsClosed(V1NetworkPolicy policy) => policy.Spec is
        { Ingress: null or { Count: 0 }, Egress: null or { Count: 0 } };

    /// <summary>The same policy without rules.</summary>
    public static V1NetworkPolicy Closed(V1NetworkPolicy policy) => new()
    {
        ApiVersion = "networking.k8s.io/v1",
        Kind = "NetworkPolicy",
        Metadata = policy.Metadata,
        Spec = new V1NetworkPolicySpec
        {
            PodSelector = policy.Spec.PodSelector,
            PolicyTypes = policy.Spec.PolicyTypes,
        },
    };

    private static string Name(ResourcePolicyIdentity identity, string purpose) =>
        $"pole-{purpose}-{identity.ResourceDeploymentId}";

    private static Dictionary<string, string> OwnerLabels(ResourcePolicyIdentity identity) =>
        new(StringComparer.Ordinal)
        {
            [PoleMetadataKeys.TenantId] = identity.TenantId,
            [PoleMetadataKeys.RuntimeCellId] = identity.RuntimeCellId,
            [PoleMetadataKeys.DeploymentTargetId] = identity.DeploymentTargetId,
            [PoleMetadataKeys.ResourceId] = identity.ResourceId,
            [PoleMetadataKeys.ResourceDeploymentId] = identity.ResourceDeploymentId,
        };
}
