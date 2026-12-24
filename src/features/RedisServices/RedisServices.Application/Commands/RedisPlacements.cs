// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Database;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceDeployments.Contracts;

namespace Pole.Features.RedisServices.Application.Commands;

internal sealed class RedisPlacements(
    LoadResourceDeploymentPlanningSnapshot loadPlacements,
    CommandTransactions transactions
)
{
    /// <summary>The service's single placement, or null when it is missing or already being deleted.</summary>
    public async Task<ResourceDeploymentPlanningItem?> LoadAsync(Redis redis, CancellationToken cancellationToken) =>
        (await transactions.InvokeOutcomeAsync<LoadedPlacement>(
            async (tx, token) => tx.Commit(
                new LoadedPlacement(
                    await loadPlacements(
                        new ResourceDeploymentPlanningRequest(
                            redis.TenantId,
                            RedisResourceDeployment.ResourceType,
                            redis.Id),
                        tx.Session,
                        token) is ResourceDeploymentPlanningSnapshot { Items: [var item] } &&
                    item.State != ResourceDeploymentPlanningState.Deleting
                        ? item
                        : null)),
            cancellationToken)).Item;

    private sealed record LoadedPlacement(
        ResourceDeploymentPlanningItem? Item
    );
}
