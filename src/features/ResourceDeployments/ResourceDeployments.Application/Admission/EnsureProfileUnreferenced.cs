// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.ResourceDeployments.Application.Mongo;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;

namespace Pole.Features.ResourceDeployments.Application.Admission;

/// <summary>Finds out whether any placement still uses a profile.</summary>
internal sealed class MongoEnsureProfileUnreferenced(
    IMongoCollection<ResourceDeployment> resourceDeployments
)
{
    public async Task<EnsureComputeProfileUnreferencedOutcome> ComputeAsync(
        string computeProfileId,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default)
    {
        ResourceDeploymentPersistenceGuards.EnsureActiveTransaction(session, "Compute profile reference checks");
        return await resourceDeployments
            .Find(session, ResourceDeploymentFilters.ReferencesComputeProfile(computeProfileId))
            .Limit(1)
            .AnyAsync(cancellationToken)
            ? new ComputeProfileReferencedByResourceDeployment(computeProfileId)
            : new ComputeProfileUnreferenced();
    }

    public async Task<EnsureStorageProfileUnreferencedOutcome> StorageAsync(
        string storageProfileId,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default)
    {
        ResourceDeploymentPersistenceGuards.EnsureActiveTransaction(session, "Storage profile reference checks");
        return await resourceDeployments
            .Find(session, ResourceDeploymentFilters.ReferencesStorageProfile(storageProfileId))
            .Limit(1)
            .AnyAsync(cancellationToken)
            ? new StorageProfileReferencedByResourceDeployment(storageProfileId)
            : new StorageProfileUnreferenced();
    }
}
