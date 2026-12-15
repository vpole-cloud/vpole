// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceDeployments.Application.Common;
using Pole.Features.ResourceDeployments.Application.Mongo;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;

namespace Pole.Features.ResourceDeployments.Application.Queries;

/// <summary>The deployment set of a resource, restricted to the deployments in the caller's read scope.</summary>
public delegate Task<IReadOnlyList<PlacementSummaryDto>> LoadVisibleResourceDeploymentSet(
    TenantReadScope scope,
    ResourceTypeId resourceType,
    string resourceId,
    CancellationToken cancellationToken);

internal sealed class MongoLoadVisibleResourceDeploymentSet(
    IMongoCollection<ResourceDeployment> resourceDeployments,
    ResourceDeploymentIsolationProjection isolation
)
{
    public async Task<IReadOnlyList<PlacementSummaryDto>> InvokeAsync(
        TenantReadScope scope,
        ResourceTypeId resourceType,
        string resourceId,
        CancellationToken cancellationToken)
    {
        var deployments = await resourceDeployments
            .Find(ResourceDeploymentFilters.VisibleForResource(scope, resourceType, resourceId))
            .SortBy(deployment => deployment.Id)
            .ToListAsync(cancellationToken);
        var policies = await isolation.LoadAsync(
            deployments.Select(item => item.ResolvedPlacement.DeploymentTargetId),
            cancellationToken);
        return deployments.Select(deployment =>
                deployment.ToPlacementSummaryDto(policies[deployment.ResolvedPlacement.DeploymentTargetId]))
            .ToArray();
    }
}
