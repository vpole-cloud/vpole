// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Workloads;

namespace Pole.Features.ResourceDeployments.Contracts;

public sealed record ResourceDeploymentPlanningRequest(
    string TenantId,
    ResourceTypeId ResourceType,
    string ResourceId
);

public enum ResourceDeploymentPlanningState
{
    Prepared,
    Active,
    Deleting,
}

public sealed record ResourceDeploymentPlanningItem(
    string DeploymentId,
    string ResourceGroupId,
    string IsolationScopeId,
    string DeploymentTargetId,
    long Revision,
    int FixedReplicas,
    ResourceDeploymentComputeConfiguration Compute,
    ResourceDeploymentPlanningState State,
    ResourceDeploymentStorageConfiguration? Storage,
    ResourceDeploymentIngressConfiguration? Ingress,
    long DeploymentTargetConfigurationRevision,
    long DesiredGeneration,
    long ResourceRevision
)
{
    /// <summary>A prepared placement has started nothing yet, so its first configuration counts as a new workload.</summary>
    public bool Runs => State == ResourceDeploymentPlanningState.Active;
}

public sealed record ResourceDeploymentPlanningSnapshot(
    string TenantId,
    ResourceTypeId ResourceType,
    string ResourceId,
    IReadOnlyList<ResourceDeploymentPlanningItem> Items
);

public sealed record ResourceDeploymentPlanningUnavailable;

public sealed record ResourceDeploymentPlanningFenced;

public sealed record ResourceDeploymentPlanningFenceRejected;

public union LoadResourceDeploymentPlanningSnapshotOutcome(
    ResourceDeploymentPlanningSnapshot,
    ResourceDeploymentPlanningUnavailable);

public union FenceResourceDeploymentPlanningSnapshotOutcome(
    ResourceDeploymentPlanningFenced,
    ResourceDeploymentPlanningFenceRejected);

public delegate Task<LoadResourceDeploymentPlanningSnapshotOutcome> LoadResourceDeploymentPlanningSnapshot(
    ResourceDeploymentPlanningRequest request,
    IClientSessionHandle session,
    CancellationToken cancellationToken);

/// <summary>
///     Takes real write fences without changing business revisions. A rejected guard requires
///     the caller to abort the entire transaction, including any preceding guards.
/// </summary>
public delegate Task<FenceResourceDeploymentPlanningSnapshotOutcome> FenceResourceDeploymentPlanningSnapshot(
    ResourceDeploymentPlanningSnapshot request,
    IClientSessionHandle session,
    CancellationToken cancellationToken);
