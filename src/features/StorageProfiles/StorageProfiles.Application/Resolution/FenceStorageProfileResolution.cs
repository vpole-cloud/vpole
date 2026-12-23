// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.StorageProfiles.Application.Mongo;
using Pole.Features.StorageProfiles.Contracts;
using Pole.Features.StorageProfiles.Domain;

namespace Pole.Features.StorageProfiles.Application.Resolution;

internal sealed class MongoFenceStorageProfileResolution(
    IMongoCollection<StorageProfile> storageProfiles
)
{
    public async Task<FenceStorageProfileResolutionOutcome> InvokeAsync(
        StorageProfileResolutionFenceRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureTransaction(session);
        StorageProfileResolution.EnsureValid(request.Selection);
        if (!StorageProfileTargetMapping.IsValidStorageClassName(request.StorageClassName))
            throw new ArgumentException("A valid resolved storage class is required.", nameof(request));

        var selection = request.Selection;
        var profile = await storageProfiles.Find(session, StorageProfileFilters.ById(selection.StorageProfileId))
            .FirstOrDefaultAsync(cancellationToken);
        if (profile is null || StorageProfileResolution.ValidatePolicy(profile, selection) is not null ||
            !profile.TargetMappings.Any(mapping => mapping.DeploymentTargetId == selection.DeploymentTargetId &&
                mapping.StorageClassName == request.StorageClassName) || profile.ResolutionFence == long.MaxValue)
            return new StorageProfileResolutionFenceRejected(selection.StorageProfileId);

        var fenced = await storageProfiles.UpdateOneAsync(
            session,
            StorageProfileFilters.AtSnapshot(profile),
            Builders<StorageProfile>.Update.Inc(candidate => candidate.ResolutionFence, 1),
            cancellationToken: cancellationToken);
        return fenced.ModifiedCount == 1
            ? new StorageProfileResolutionFenced()
            : new StorageProfileResolutionFenceRejected(selection.StorageProfileId);
    }

    private static void EnsureTransaction(IClientSessionHandle session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!session.IsInTransaction)
            throw new InvalidOperationException(
                "Storage-profile resolution fencing must run inside the logical resource transaction.");
    }
}
