// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.SeaweedFS.Application.Mongo;
using Pole.Features.SeaweedFS.Domain;

namespace Pole.Features.SeaweedFS.Application.Services;

/// <summary>The instance that holds a name, also while it waits for its purge.</summary>
public delegate Task<SeaweedFSService?> LoadSeaweedFSByName(
    string tenantId,
    string name,
    CancellationToken cancellationToken);

/// <summary>The same revision again, inside the command's transaction. Null when the instance changed.</summary>
public delegate Task<SeaweedFSService?> ReloadSeaweedFS(
    SeaweedFSService read,
    IClientSessionHandle session,
    CancellationToken cancellationToken);

internal sealed class MongoLoadSeaweedFSByName(
    IMongoCollection<SeaweedFSService> services
)
{
    public async Task<SeaweedFSService?> InvokeAsync(
        string tenantId,
        string name,
        CancellationToken cancellationToken) => await services.Find(SeaweedFSFilters.ByName(tenantId, name))
        .FirstOrDefaultAsync(cancellationToken);

    /// <summary>Git advances only the planning fence when it enters, so the fence is read again and not compared.</summary>
    public async Task<SeaweedFSService?> ReloadAsync(
        SeaweedFSService read,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (!session.IsInTransaction)
            throw new InvalidOperationException("A repeated SeaweedFS read requires a transaction.");
        var current = await services.Find(session, SeaweedFSFilters.ById(read.TenantId, read.Id))
            .FirstOrDefaultAsync(cancellationToken);
        return current?.Revision == read.Revision ? current : null;
    }
}
