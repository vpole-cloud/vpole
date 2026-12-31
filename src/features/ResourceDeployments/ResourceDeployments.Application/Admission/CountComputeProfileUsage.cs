// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.ResourceDeployments.Application.Mongo;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Workloads;

namespace Pole.Features.ResourceDeployments.Application.Admission;

/// <summary>Counts what <see cref="MongoEnsureProfileUnreferenced" /> would refuse a deletion for.</summary>
internal sealed class MongoCountComputeProfileUsage(
    IMongoCollection<ResourceDeployment> resourceDeployments,
    LoadRegisteredResources loadRegisteredResources
)
{
    public async Task<ComputeProfileUsage> InvokeAsync(
        string computeProfileId,
        CancellationToken cancellationToken = default)
    {
        var placements = await resourceDeployments
            .Find(ResourceDeploymentFilters.ReferencesComputeProfile(computeProfileId))
            .Project(deployment => new
            {
                deployment.TenantId,
                deployment.ResourceType,
                deployment.ResourceId,
                deployment.DesiredOperation,
            })
            .ToListAsync(cancellationToken);
        // A resource can have a placement on each of several targets.
        var resources = placements.GroupBy(placement => (placement.ResourceType, placement.ResourceId)).ToList();
        var deleted = resources
            .Where(resource => resource.All(placement =>
                placement.DesiredOperation == ResourceDeploymentOperation.Delete))
            .Select(resource => resource.Key)
            .ToHashSet();
        // The placement of a deleted resource that is still kept looks like any other. Its registration says so.
        foreach (var tenant in placements.GroupBy(placement => placement.TenantId))
        {
            var registered = await loadRegisteredResources(
                new LoadRegisteredResourcesRequest(
                    tenant.Key,
                    tenant.Select(placement => new RegisteredResourceIdentity(
                            ResourceTypeId.Create(placement.ResourceType),
                            placement.ResourceId))
                        .Distinct()
                        .ToList()),
                cancellationToken);
            deleted.UnionWith(
                registered.Where(resource => resource.KeptUntilUtc is not null)
                    .Select(resource => (resource.ResourceTypeId.Value, resource.ResourceId)));
        }

        return new(
            resources.Count,
            placements.Select(placement => placement.TenantId).Distinct().Count(),
            deleted.Count);
    }
}
