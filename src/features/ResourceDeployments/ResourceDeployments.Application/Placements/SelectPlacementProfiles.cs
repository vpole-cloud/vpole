// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.ResourceDeployments.Application.Common;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.StorageProfiles.Contracts;

namespace Pole.Features.ResourceDeployments.Application.Placements;

internal sealed class PlacementProfileSelector(
    ResolveComputeProfile resolveCompute,
    ResolveStorageProfile resolveStorage
)
{
    public async Task<SelectPlacementComputeOutcome> SelectComputeAsync(
        PlacementProfileSelection selection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (CurrentOnTarget(selection) is { } current && current.Compute.ComputeProfileId == selection.ProfileId)
            return current.Compute;

        return await resolveCompute(
            new ComputeProfileResolutionRequest(
                selection.ProfileId,
                selection.DeploymentTargetId,
                selection.TenantId,
                selection.ResourceType),
            cancellationToken) is ResolvedComputeProfile compute
            ? compute.ToDomain().ToContract(compute.DeploymentTargetId)
            : new PlacementProfileUnavailable(selection.ProfileId);
    }

    public async Task<SelectPlacementStorageOutcome> SelectStorageAsync(
        PlacementProfileSelection selection,
        int sizeGb,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (CurrentOnTarget(selection)?.Storage is { } current && current.StorageProfileId == selection.ProfileId)
            return new SelectedPlacementStorage(current, DisplayName: null);

        return await resolveStorage(
            new StorageProfileResolutionRequest(
                selection.ProfileId,
                selection.DeploymentTargetId,
                selection.TenantId,
                selection.ResourceType,
                sizeGb),
            cancellationToken) is ResolvedStorageProfile storage
            ? new SelectedPlacementStorage(
                new ResourceDeploymentStorageConfiguration(storage.ProfileId, storage.StorageClassName),
                storage.DisplayName)
            : new PlacementProfileUnavailable(selection.ProfileId);
    }

    private static ResourceDeploymentPlanningItem? CurrentOnTarget(PlacementProfileSelection selection) =>
        selection.Current?.DeploymentTargetId == selection.DeploymentTargetId ? selection.Current : null;
}
