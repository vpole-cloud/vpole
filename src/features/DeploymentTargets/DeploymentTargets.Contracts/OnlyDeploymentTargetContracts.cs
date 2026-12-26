// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Workloads;

namespace Pole.Features.DeploymentTargets.Contracts;

/// <summary>
///     <see cref="AlreadyRuns" /> has the meaning of <see cref="DeploymentTargetPlanningRequest.AlreadyRuns" />.
/// </summary>
public sealed record OnlyDeploymentTargetRequest(
    string TenantId,
    ResourceTypeId ResourceType,
    bool AlreadyRuns
);

/// <summary>
///     The cluster of this installation for a declared workload, or null when it cannot take the workload now.
/// </summary>
public delegate Task<DeploymentTargetLookupDto?> ResolveOnlyDeploymentTarget(
    OnlyDeploymentTargetRequest request,
    CancellationToken cancellationToken = default);
