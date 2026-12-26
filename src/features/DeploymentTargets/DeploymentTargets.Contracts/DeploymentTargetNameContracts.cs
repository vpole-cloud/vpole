// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Workloads;

namespace Pole.Features.DeploymentTargets.Contracts;

/// <summary>
///     <see cref="AlreadyRuns" /> has the meaning of <see cref="DeploymentTargetPlanningRequest.AlreadyRuns" />.
/// </summary>
public sealed record NamedDeploymentTargetRequest(
    string TenantId,
    ResourceTypeId ResourceType,
    string Name,
    bool AlreadyRuns = false
);

public sealed record NamedDeploymentTargetUnavailable(
    string Name
);

public sealed record NamedDeploymentTargetAmbiguous(
    string Name
);

public union ResolveNamedDeploymentTargetOutcome(
    DeploymentTargetLookupDto,
    NamedDeploymentTargetUnavailable,
    NamedDeploymentTargetAmbiguous,
    DeploymentTargetNewWorkloadAdmissionError);

public delegate Task<ResolveNamedDeploymentTargetOutcome> ResolveNamedDeploymentTarget(
    NamedDeploymentTargetRequest request,
    CancellationToken cancellationToken = default);
