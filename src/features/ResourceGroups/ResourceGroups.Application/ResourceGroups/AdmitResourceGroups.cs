// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.ResourceGroups.Application.Mongo;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.ResourceGroups.Domain;

namespace Pole.Features.ResourceGroups.Application.ResourceGroups;

internal sealed class MongoAdmitResourceGroups(
    IMongoCollection<ResourceGroup> groups
)
{
    public async Task<AdmitResourceGroupsOutcome> InvokeAsync(
        AdmitResourceGroupsRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default)
    {
        if (!session.IsInTransaction)
            throw new InvalidOperationException("Resource group admission requires a transaction.");

        var ids = request.ResourceGroupIds.Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0)
            return new ResourceGroupsAdmitted();

        var active = ResourceGroupFilters.Active(request.TenantId, ids);
        var fence = await groups.UpdateManyAsync(
            session,
            active,
            Builders<ResourceGroup>.Update.Inc(group => group.RegistrationFence, 1),
            cancellationToken: cancellationToken);
        if (fence.ModifiedCount == ids.Length)
            return new ResourceGroupsAdmitted();

        var found = await groups.Find(session, active).Project(group => group.Id).ToListAsync(cancellationToken);
        return new ResourceGroupsUnavailable(ids.Except(found, StringComparer.Ordinal).ToArray());
    }
}

internal sealed class MongoLoadResourceGroupNames(
    IMongoCollection<ResourceGroup> groups
)
{
    public async Task<IReadOnlyDictionary<string, string>> InvokeAsync(
        string tenantId,
        IReadOnlyCollection<string> resourceGroupIds,
        CancellationToken cancellationToken = default)
    {
        var found = await groups.Find(ResourceGroupFilters.Active(tenantId, resourceGroupIds))
            .ToListAsync(cancellationToken);
        return found.ToDictionary(group => group.Id, group => group.Name, StringComparer.Ordinal);
    }
}
