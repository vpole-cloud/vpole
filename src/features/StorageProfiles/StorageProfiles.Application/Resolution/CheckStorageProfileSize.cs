// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.StorageProfiles.Application.Mongo;
using Pole.Features.StorageProfiles.Contracts;
using Pole.Features.StorageProfiles.Domain;

namespace Pole.Features.StorageProfiles.Application.Resolution;

internal sealed class MongoCheckStorageProfileSize(
    IMongoCollection<StorageProfile> profiles
)
{
    public async Task<CheckStorageProfileSizeOutcome> InvokeAsync(
        string storageProfileId,
        int sizeGb,
        CancellationToken cancellationToken = default)
    {
        var profile = await profiles.Find(StorageProfileFilters.ById(storageProfileId))
            .FirstOrDefaultAsync(cancellationToken);
        if (profile is null)
            return new StorageProfileResolutionError(new StorageProfileNotFound(storageProfileId));

        return StorageProfileResolution.AllowsSize(profile, sizeGb)
            ? new StorageProfileSizeAllowed()
            : new StorageProfileResolutionError(new StorageProfileSizeNotAllowed(storageProfileId, sizeGb));
    }
}
