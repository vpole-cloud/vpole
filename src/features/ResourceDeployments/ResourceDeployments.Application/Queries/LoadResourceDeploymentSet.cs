// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceDeployments.Application.Common;
using Pole.Features.ResourceDeployments.Application.Mongo;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;

namespace Pole.Features.ResourceDeployments.Application.Queries;

internal sealed class MongoLoadResourceDeploymentSet(
    IMongoCollection<ResourceDeployment> resourceDeployments,
    ResourceDeploymentIsolationProjection isolation
)
{
    public async Task<IReadOnlyList<PlacementSummaryDto>> InvokeAsync(
        LoadResourceDeploymentSetRequest request,
        CancellationToken cancellationToken = default) => await SummarizeAsync(
        await resourceDeployments
            .Find(ResourceDeploymentFilters.ForResource(request.TenantId, request.ResourceType, request.ResourceId))
            .SortBy(deployment => deployment.Id)
            .ToListAsync(cancellationToken),
        cancellationToken);

    public async Task<IReadOnlyList<PlacementSummaryDto>> InvokeVisibleAsync(
        TenantReadScope scope,
        ResourceTypeId resourceType,
        string resourceId,
        CancellationToken cancellationToken) => await SummarizeAsync(
        await resourceDeployments
            .Find(ResourceDeploymentFilters.VisibleForResource(scope, resourceType, resourceId))
            .SortBy(deployment => deployment.Id)
            .ToListAsync(cancellationToken),
        cancellationToken);

    private async Task<IReadOnlyList<PlacementSummaryDto>> SummarizeAsync(
        List<ResourceDeployment> deployments,
        CancellationToken cancellationToken)
    {
        var policies = await isolation.LoadAsync(
            deployments.Select(item => item.ResolvedPlacement.DeploymentTargetId),
            cancellationToken);
        return deployments.Select(deployment =>
                deployment.ToPlacementSummaryDto(policies[deployment.ResolvedPlacement.DeploymentTargetId]))
            .ToArray();
    }
}
