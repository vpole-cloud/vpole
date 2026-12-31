// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Workloads;

namespace Pole.Features.ResourceDeployments.Contracts;

/// <summary>The placement and revisions that a policy write is fenced by.</summary>
public sealed record ResourcePolicyIdentity(
    string TenantId,
    ResourceTypeId ResourceType,
    string ResourceId,
    string ResourceDeploymentId,
    string RuntimeCellId,
    string DeploymentTargetId,
    string KubernetesNamespace,
    long DeploymentDesiredGeneration,
    long TargetWorkloadConfigurationRevision
);

/// <summary>
///     The outbound traffic a provider needs for its own pods. Traffic to other resources comes from connections.
///     Destination names refer to the operator's configuration of the deployment target.
/// </summary>
/// <param name="PeerTcpPorts">Ports between the pods of this same deployment.</param>
/// <param name="RequiredDestinations">The workload cannot run without these.</param>
/// <param name="OptionalDestinations">Opened when the operator has configured them.</param>
/// <param name="InternetAccess">
///     Opens public addresses, except those the operator has configured and those of the API server.
/// </param>
public sealed record ResourceEgressRules(
    ImmutableList<NetworkPort> PeerTcpPorts,
    ImmutableList<string> RequiredDestinations,
    ImmutableList<string> OptionalDestinations,
    bool InternetAccess
)
{
    /// <summary>Nothing beyond the runtime cell baseline and declared connections.</summary>
    public static ResourceEgressRules None { get; } = new([], [], [], InternetAccess: false);
}

/// <param name="Identity">The deployment whose pods the policy selects.</param>
/// <param name="Rules">Null closes the policy when the deployment is deleted.</param>
public sealed record ResourceEgressPolicyRequest(
    ResourcePolicyIdentity Identity,
    ResourceEgressRules? Rules
)
{
    public static ResourceEgressPolicyRequest Create(
        ResourceDeploymentReconciliationSnapshot deployment,
        ResourceEgressRules? rules) => new(
        new ResourcePolicyIdentity(
            deployment.TenantId,
            deployment.ResourceType,
            deployment.ResourceId,
            deployment.Id,
            deployment.RuntimeCellId,
            deployment.Placement.DeploymentTargetId,
            deployment.Placement.KubernetesNamespace,
            deployment.DesiredGeneration,
            deployment.Placement.TargetWorkloadConfigurationRevision),
        rules);
}

public sealed record ResourceEgressPolicyApplied;

/// <summary>The policy is not in place. A later reconciliation can succeed unless the name is taken.</summary>
/// <param name="OwnershipConflict">The name belongs to someone else.</param>
/// <param name="ClusterDidNotAnswer">
///     The only reason is a missing answer of the cluster. False when the policy was already seen to be missing or
///     different.
/// </param>
public sealed record ResourceEgressPolicyNotApplied(
    bool OwnershipConflict,
    bool ClusterDidNotAnswer = false
);

/// <summary>The policy is in place without this required destination, which the target does not configure.</summary>
public sealed record ResourceEgressPolicyDestinationUnavailable(
    string Destination
);

/// <summary>
///     The policy was left as it was: internet access must exclude the addresses of the API server, and vPole could not
///     learn them. A later reconciliation can succeed.
/// </summary>
public sealed record ResourceEgressPolicyApiServerUnknown;

public union ReconcileResourceEgressPolicyOutcome(
    ResourceEgressPolicyApplied,
    ResourceEgressPolicyNotApplied,
    ResourceEgressPolicyDestinationUnavailable,
    ResourceEgressPolicyApiServerUnknown);

public delegate Task<ReconcileResourceEgressPolicyOutcome> ReconcileResourceEgressPolicy(
    ResourceEgressPolicyRequest request,
    CancellationToken cancellationToken = default);
