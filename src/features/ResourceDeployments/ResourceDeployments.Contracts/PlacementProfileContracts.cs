// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Workloads;

namespace Pole.Features.ResourceDeployments.Contracts;

/// <summary>
///     The profile that a workload names for one placement. <see cref="Current" /> is the existing placement on that
///     target, or null when the placement is new.
/// </summary>
public sealed record PlacementProfileSelection(
    string TenantId,
    ResourceTypeId ResourceType,
    string ProfileId,
    string DeploymentTargetId,
    ResourceDeploymentPlanningItem? Current
);

/// <summary>The placement does not use the profile yet and may not select it.</summary>
public sealed record PlacementProfileUnavailable(
    string ProfileId
);

/// <summary>
///     The display name is null when the placement keeps its storage: a placement stores only the profile ID.
/// </summary>
public sealed record SelectedPlacementStorage(
    ResourceDeploymentStorageConfiguration Configuration,
    string? DisplayName
);

public union SelectPlacementComputeOutcome(ResourceDeploymentComputeConfiguration, PlacementProfileUnavailable);

public union SelectPlacementStorageOutcome(SelectedPlacementStorage, PlacementProfileUnavailable);

/// <summary>
///     Returns the values stored in the placement when it already uses the profile, even if the profile is disabled or
///     closed to the tenant. Otherwise the profile must be available. This is a read: creating or changing the
///     placement repeats the check and locks the profile.
/// </summary>
public delegate Task<SelectPlacementComputeOutcome> SelectPlacementCompute(
    PlacementProfileSelection selection,
    CancellationToken cancellationToken = default);

/// <inheritdoc cref="SelectPlacementCompute" />
public delegate Task<SelectPlacementStorageOutcome> SelectPlacementStorage(
    PlacementProfileSelection selection,
    int sizeGb,
    CancellationToken cancellationToken = default);
