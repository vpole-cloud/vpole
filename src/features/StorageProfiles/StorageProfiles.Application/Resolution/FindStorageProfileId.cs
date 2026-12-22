// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.StorageProfiles.Application.Mongo;
using Pole.Features.StorageProfiles.Domain;
using Pole.Workloads;

namespace Pole.Features.StorageProfiles.Application.Resolution;

internal sealed class MongoFindStorageProfileId(
    IMongoCollection<StorageProfile> storageProfiles
)
{
    public async Task<string?> InvokeAsync(string technicalName, CancellationToken cancellationToken = default)
    {
        ResourceTechnicalName.Require(technicalName);
        return await storageProfiles.Find(StorageProfileFilters.ByTechnicalName(technicalName))
            .Project(profile => profile.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }
}
