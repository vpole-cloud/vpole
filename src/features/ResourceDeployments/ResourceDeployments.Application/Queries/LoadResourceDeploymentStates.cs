// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.ResourceDeployments.Application.Common;
using Pole.Features.ResourceDeployments.Application.Mongo;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;

namespace Pole.Features.ResourceDeployments.Application.Queries;

internal sealed class MongoLoadResourceDeploymentStates(
    IMongoCollection<ResourceDeployment> resourceDeployments
)
{
    public async Task<IReadOnlyDictionary<string, ResourceDeploymentStateDto>> InvokeAsync(
        LoadResourceDeploymentsRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request.ResourceIds);
        // A plugin may register a resource under any ID, but a deployment only has a resource with an ObjectId.
        var resourceIds = request.ResourceIds.Where(id => ObjectId.TryParse(id, out _)).ToArray();
        if (resourceIds.Length == 0)
            return new Dictionary<string, ResourceDeploymentStateDto>();

        var deployments = await resourceDeployments
            .Find(ResourceDeploymentFilters.ForResources(request.TenantId, request.ResourceType, resourceIds))
            .ToListAsync(cancellationToken);
        // Several placements have no single state, and choosing one would hide the others.
        return deployments.GroupBy(deployment => deployment.ResourceId, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().ToStateDto(), StringComparer.Ordinal);
    }
}
