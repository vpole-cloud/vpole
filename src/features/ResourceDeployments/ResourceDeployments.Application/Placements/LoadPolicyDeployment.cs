// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.ResourceDeployments.Application.Mongo;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;

namespace Pole.Features.ResourceDeployments.Application.Placements;

internal delegate Task<ResourceDeployment?> LoadPolicyDeployment(
    ResourcePolicyIdentity identity,
    CancellationToken cancellationToken = default);

internal sealed class MongoLoadPolicyDeployment(
    IMongoCollection<ResourceDeployment> resourceDeployments
)
{
    public async Task<ResourceDeployment?> InvokeAsync(
        ResourcePolicyIdentity identity,
        CancellationToken cancellationToken = default) => await resourceDeployments
        .Find(
            ResourceDeploymentFilters.ForExactDeployment(
                identity.TenantId,
                identity.ResourceType,
                identity.ResourceId,
                identity.ResourceDeploymentId))
        .FirstOrDefaultAsync(cancellationToken);
}
