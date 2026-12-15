// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceDeployments.Application.Mongo;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;

namespace Pole.Features.ResourceDeployments.Application.Queries;

/// <summary>
///     Finds the group of a deployment the caller can see, for the Mediator's resource-group check. A deployment
///     belongs to its resource's group. One outside the read scope is reported with <see cref="NotFound" />, the
///     feature's own 404.
/// </summary>
internal sealed class ResourceDeploymentGroupLocator(
    IMongoCollection<ResourceDeployment> deployments
) : IResourceGroupLocator<ResourceDeployment>
{
    public static ResourceNotFoundProblem NotFound { get; } = new(
        "resource-deployments.not-found",
        "Resource deployment not found",
        "deploymentId");

    public Task<string?> LocateAsync(
        TenantReadScope scope,
        string resourceId,
        CancellationToken cancellationToken) => deployments
        .Find(ResourceDeploymentFilters.VisibleById(scope, resourceId))
        .Project(deployment => (string?)deployment.ResourceGroupId)
        .FirstOrDefaultAsync(cancellationToken);
}

/// <summary>The deployment set of a resource, restricted to deployments the caller can see.</summary>
public delegate Task<IReadOnlyList<PlacementSummaryDto>> LoadVisibleResourceDeploymentSet(
    TenantReadScope scope,
    ResourceTypeId resourceType,
    string resourceId,
    CancellationToken cancellationToken);
