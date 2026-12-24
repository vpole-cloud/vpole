// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.ResourceDeployments.Contracts;

/// <summary>
///     Reads the placement of a resource that has exactly one. Null when it is missing or already being deleted. The
///     read takes part in the transaction that the scope joined, if any.
/// </summary>
public delegate Task<ResourceDeploymentPlanningItem?> LoadSinglePlacement(
    ResourceDeploymentPlanningRequest request,
    CancellationToken cancellationToken = default);
