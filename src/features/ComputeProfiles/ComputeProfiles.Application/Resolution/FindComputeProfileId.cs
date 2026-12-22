// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.ComputeProfiles.Application.Mongo;
using Pole.Features.ComputeProfiles.Domain;
using Pole.Workloads;

namespace Pole.Features.ComputeProfiles.Application.Resolution;

internal sealed class MongoFindComputeProfileId(
    IMongoCollection<ComputeProfile> computeProfiles
)
{
    public async Task<string?> InvokeAsync(string technicalName, CancellationToken cancellationToken = default)
    {
        ResourceTechnicalName.Require(technicalName);
        return await computeProfiles.Find(ComputeProfileFilters.ByTechnicalName(technicalName))
            .Project(profile => profile.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }
}
