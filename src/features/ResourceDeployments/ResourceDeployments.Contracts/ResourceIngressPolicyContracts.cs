// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Workloads;

namespace Pole.Features.ResourceDeployments.Contracts;

/// <summary>
///     A provider-owned ingress path resolved by resource type and purpose. When its source is optional, a target without
///     it keeps the path closed, and that is not a failure.
/// </summary>
public sealed record ResourceIngressPolicyDefinition(
    ResourceTypeId ResourceType,
    string Purpose,
    bool RequiresIngressPlacement,
    Func<ImmutableList<NetworkPort>, bool> AllowsPorts,
    Func<ResourceIngressPolicyRequest, ImmutableDictionary<string, string>> DestinationPodLabels,
    Func<ResourceIngressPolicyRequest, ResourceIngressPolicyTargetSources, ResourceIngressPolicyNetworkSource?>
        ResolveSource,
    bool SourceIsOptional = false
);

public sealed record ResourceIngressPolicyTargetSources(
    IReadOnlyDictionary<string, ResourceIngressPolicyNetworkSource?> Sources
)
{
    public ResourceIngressPolicyNetworkSource? Get(string name) =>
        Sources.TryGetValue(name, out var source) ? source : null;
}

public closed record ResourceIngressPolicyNetworkSource;

public sealed record ResourceIngressPolicyPodSource(
    string Namespace,
    ImmutableDictionary<string, string> PodLabels
) : ResourceIngressPolicyNetworkSource;

public sealed record ResourceIngressPolicyCidrSource(
    string Cidr
) : ResourceIngressPolicyNetworkSource;

/// <summary>
///     Both revisions advance independently. An empty port list closes an existing policy and creates none.
///     The registered provider definition resolves the source from the current target configuration.
/// </summary>
public sealed record ResourceIngressPolicyRequest(
    string TenantId,
    ResourceTypeId ResourceType,
    string ResourceId,
    string ResourceDeploymentId,
    string RuntimeCellId,
    string DeploymentTargetId,
    string KubernetesNamespace,
    string Purpose,
    long DeploymentDesiredGeneration,
    long TargetWorkloadConfigurationRevision,
    ImmutableList<NetworkPort> AllowedTcpPorts
);

public sealed record ResourceIngressPolicyApplied;

public sealed record ResourceIngressPolicyStaleRevision;

public sealed record ResourceIngressPolicyPlacementMismatch;

public sealed record ResourceIngressPolicyOwnershipConflict;

/// <param name="ClusterDidNotAnswer">
///     The only reason is a missing answer of the cluster. False when the policy was already seen to be missing or
///     different.
/// </param>
public sealed record ResourceIngressPolicyUnavailable(
    bool ClusterDidNotAnswer = false
);

public sealed record ResourceIngressPolicySourceUnavailable;

public union ReconcileResourceIngressPolicyOutcome(
    ResourceIngressPolicyApplied,
    ResourceIngressPolicyStaleRevision,
    ResourceIngressPolicyPlacementMismatch,
    ResourceIngressPolicyOwnershipConflict,
    ResourceIngressPolicyUnavailable,
    ResourceIngressPolicySourceUnavailable);

public delegate Task<ReconcileResourceIngressPolicyOutcome> ReconcileResourceIngressPolicy(
    ResourceIngressPolicyRequest request,
    CancellationToken cancellationToken = default);

/// <summary>
///     Lets the telemetry collector of the target reach the metrics ports of a deployment. Without ports or without a
///     collector the path is closed.
/// </summary>
public delegate Task<ReconcileResourceIngressPolicyOutcome> ReconcileResourceMetricsPolicy(
    ResourceDeploymentReconciliationSnapshot deployment,
    ImmutableList<NetworkPort> ports,
    CancellationToken cancellationToken = default);
