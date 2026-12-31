// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Domain;

namespace Pole.Features.SeaweedFS.Application.Services;

internal sealed class MongoFindDeletedSeaweedFS(
    IMongoCollection<SeaweedFSService> services
) : IDeletedResourceFinder
{
    public ResourceTypeId ResourceType => SeaweedFSResourceDeployment.ResourceType;

    public async Task<IReadOnlyCollection<string>> FindAsync(
        IReadOnlyCollection<string> resourceIds,
        CancellationToken cancellationToken = default)
    {
        // A platform read over all tenants: it learns only which of the given IDs are deleted.
        var instances = await services
            .Find(Builders<SeaweedFSService>.Filter.In(service => service.Id, resourceIds))
            .ToListAsync(cancellationToken);
        return
        [
            .. instances
                .Where(service => service.Lifecycle is not (PreparedSeaweedFSLifecycle or ActiveSeaweedFSLifecycle))
                .Select(service => service.Id),
        ];
    }
}
