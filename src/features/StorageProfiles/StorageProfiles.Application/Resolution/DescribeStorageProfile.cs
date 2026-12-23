// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.StorageProfiles.Application.Mongo;
using Pole.Features.StorageProfiles.Contracts;
using Pole.Features.StorageProfiles.Domain;

namespace Pole.Features.StorageProfiles.Application.Resolution;

internal sealed class MongoDescribeStorageProfile(
    IMongoCollection<StorageProfile> storageProfiles
)
{
    public async Task<StorageProfileDescription?> InvokeAsync(
        string storageProfileId,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default)
    {
        var profile = await storageProfiles.Find(session, StorageProfileFilters.ById(storageProfileId))
            .FirstOrDefaultAsync(cancellationToken);
        return profile is null
            ? null
            : new(profile.Id, profile.DisplayName, profile.MediaType, profile.PerformanceTier);
    }
}
