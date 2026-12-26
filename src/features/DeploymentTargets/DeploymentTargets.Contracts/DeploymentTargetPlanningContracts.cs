// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Workloads;

namespace Pole.Features.DeploymentTargets.Contracts;

/// <summary>
///     The target that a declared workload needs. <see cref="AlreadyRuns" /> says that the workload already runs there
///     with these capabilities. A change of it is accepted while the cluster takes no new workloads; the later checks
///     decide when it is applied.
/// </summary>
public sealed record DeploymentTargetPlanningRequest(
    string TenantId,
    ResourceTypeId ResourceType,
    string? IsolationScopeId,
    string DeploymentTargetId,
    DeploymentTargetRequiredCapabilities RequiredCapabilities,
    bool AlreadyRuns,
    string? RequiredNetworkSource = null
);

public sealed record DeploymentTargetPlanningSnapshot(
    DeploymentTargetPlanningRequest Request,
    DeploymentTargetLookupDto Target
);

public sealed record DeploymentTargetPlanningUnavailable(
    DeploymentTargetNewWorkloadAdmissionError Error
);

public sealed record DeploymentTargetPlanningFenced;

public sealed record DeploymentTargetPlanningFenceRejected;

public union ResolveDeploymentTargetPlanningSnapshotOutcome(
    DeploymentTargetPlanningSnapshot,
    DeploymentTargetPlanningUnavailable);

public union FenceDeploymentTargetPlanningSnapshotOutcome(
    DeploymentTargetPlanningFenced,
    DeploymentTargetPlanningFenceRejected);

public delegate Task<ResolveDeploymentTargetPlanningSnapshotOutcome> ResolveDeploymentTargetPlanningSnapshot(
    DeploymentTargetPlanningRequest request,
    IClientSessionHandle session,
    CancellationToken cancellationToken);

/// <summary>
///     Takes real write fences without changing business revisions. A rejected guard requires
///     the caller to abort the entire transaction, including any preceding guards.
/// </summary>
public delegate Task<FenceDeploymentTargetPlanningSnapshotOutcome> FenceDeploymentTargetPlanningSnapshot(
    DeploymentTargetPlanningSnapshot request,
    IClientSessionHandle session,
    CancellationToken cancellationToken);
