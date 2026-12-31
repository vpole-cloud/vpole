// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.ResourceDeployments.Application.Mongo;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;

namespace Pole.Features.ResourceDeployments.Application.Admission;

/// <summary>Counts what <see cref="MongoEnsureProfileUnreferenced" /> would refuse a deletion for.</summary>
internal sealed class MongoCountProfileUsage(
    IMongoCollection<ResourceDeployment> resourceDeployments,
    IEnumerable<IDeletedResourceFinder> deletedResources
)
{
    public Task<ProfileUsage> ComputeAsync(string computeProfileId, CancellationToken cancellationToken = default) =>
        CountAsync(
            resourceDeployments.Find(ResourceDeploymentFilters.ReferencesComputeProfile(computeProfileId)),
            cancellationToken);

    public Task<ProfileUsage> StorageAsync(string storageProfileId, CancellationToken cancellationToken = default) =>
        CountAsync(
            resourceDeployments.Find(ResourceDeploymentFilters.ReferencesStorageProfile(storageProfileId)),
            cancellationToken);

    private async Task<ProfileUsage> CountAsync(
        IFindFluent<ResourceDeployment, ResourceDeployment> references,
        CancellationToken cancellationToken)
    {
        var placements = await references.Project(deployment => new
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
        foreach (var finder in deletedResources)
        {
            var type = finder.ResourceType.Value;
            var ids = resources.Where(resource => resource.Key.ResourceType == type)
                .Select(resource => resource.Key.ResourceId)
                .ToList();
            if (ids.Count > 0)
                deleted.UnionWith((await finder.FindAsync(ids, cancellationToken)).Select(id => (type, id)));
        }

        return new(
            resources.Count,
            placements.Select(placement => placement.TenantId).Distinct().Count(),
            deleted.Count);
    }
}
