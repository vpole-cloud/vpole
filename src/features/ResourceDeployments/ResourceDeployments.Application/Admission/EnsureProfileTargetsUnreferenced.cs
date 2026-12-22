// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.ResourceDeployments.Application.Mongo;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;

namespace Pole.Features.ResourceDeployments.Application.Admission;

/// <summary>Finds the deployment targets on which placements still use a profile.</summary>
internal sealed class MongoEnsureProfileTargetsUnreferenced(
    IMongoCollection<ResourceDeployment> resourceDeployments
)
{
    public async Task<EnsureComputeProfileTargetsUnreferencedOutcome> ComputeAsync(
        EnsureComputeProfileTargetsUnreferencedRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureTransaction(session);
        using var targets = await resourceDeployments.DistinctAsync(
            session,
            deployment => deployment.ResolvedPlacement.DeploymentTargetId,
            ResourceDeploymentFilters.ReferencesComputeProfileOnTargets(
                request.ComputeProfileId,
                request.DeploymentTargetIds),
            cancellationToken: cancellationToken);
        var referenced = await ReadAsync(targets, cancellationToken);
        return referenced.Count == 0
            ? new ComputeProfileTargetsUnreferenced()
            : new ComputeProfileTargetsReferenced(request.ComputeProfileId, referenced);
    }

    public async Task<EnsureStorageProfileTargetsUnreferencedOutcome> StorageAsync(
        EnsureStorageProfileTargetsUnreferencedRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureTransaction(session);
        using var targets = await resourceDeployments.DistinctAsync(
            session,
            deployment => deployment.ResolvedPlacement.DeploymentTargetId,
            ResourceDeploymentFilters.ReferencesStorageProfileOnTargets(
                request.StorageProfileId,
                request.DeploymentTargetIds),
            cancellationToken: cancellationToken);
        var referenced = await ReadAsync(targets, cancellationToken);
        return referenced.Count == 0
            ? new StorageProfileTargetsUnreferenced()
            : new StorageProfileTargetsReferenced(request.StorageProfileId, referenced);
    }

    private static async Task<IReadOnlyList<string>> ReadAsync(
        IAsyncCursor<string> targets,
        CancellationToken cancellationToken) =>
        (await targets.ToListAsync(cancellationToken)).Order(StringComparer.Ordinal).ToArray();

    private static void EnsureTransaction(IClientSessionHandle session) =>
        ResourceDeploymentPersistenceGuards.EnsureActiveTransaction(session, "Resource deployment reference checks");
}
