// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Database;
using Pole.Features.ResourceDeployments.Contracts;

namespace Pole.Features.ResourceDeployments.Application.Planning;

internal sealed class SinglePlacementReader(
    LoadResourceDeploymentPlanningSnapshot loadPlacements,
    CommandTransactions transactions
)
{
    public async Task<ResourceDeploymentPlanningItem?> LoadAsync(
        ResourceDeploymentPlanningRequest request,
        CancellationToken cancellationToken) => (await transactions.InvokeOutcomeAsync<LoadedPlacement>(
        async (tx, token) => tx.Commit(
            new LoadedPlacement(
                await loadPlacements(request, tx.Session, token) is ResourceDeploymentPlanningSnapshot
                {
                    Items: [var item],
                } && item.State != ResourceDeploymentPlanningState.Deleting
                    ? item
                    : null)),
        cancellationToken)).Item;

    private sealed record LoadedPlacement(
        ResourceDeploymentPlanningItem? Item
    );
}
