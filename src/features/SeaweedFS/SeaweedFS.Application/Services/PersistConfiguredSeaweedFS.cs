// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.GitOps.Contracts;
using Pole.Features.SeaweedFS.Application.Commands;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Mongo;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.SeaweedFS.Events;

namespace Pole.Features.SeaweedFS.Application.Services;

public sealed record SeaweedFSConfiguration(
    SeaweedFSService Current,
    SeaweedFSService Replacement
);

public sealed record SeaweedFSConfigured;

public union PersistConfiguredSeaweedFSOutcome(
    SeaweedFSConfigured,
    SeaweedFSUpdateConflict,
    SeaweedFSGitOwnedConfiguration);

/// <summary>Stores an activated or changed instance with its event, unless Git owns it and the actor is not that source.</summary>
public delegate Task<PersistConfiguredSeaweedFSOutcome> PersistConfiguredSeaweedFS(
    SeaweedFSConfiguration request,
    IClientSessionHandle session,
    CancellationToken cancellationToken);

internal sealed class MongoPersistConfiguredSeaweedFS(
    IMongoCollection<SeaweedFSService> services,
    StoreOutboxWrites storeOutboxWrites,
    IGitOwnership git
)
{
    public async Task<PersistConfiguredSeaweedFSOutcome> InvokeAsync(
        SeaweedFSConfiguration request,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var (current, replacement) = request;
        if (!session.IsInTransaction)
            throw new InvalidOperationException("A SeaweedFS change requires a transaction.");

        if (!await git.AllowsApplyAsync(
                new GitOwnedResourceRequest(current.TenantId, SeaweedFSResourceDeployment.GitOpsKind, current.Id),
                session,
                cancellationToken))
            return new SeaweedFSGitOwnedConfiguration(current.Id);

        var replaced = await services.ReplaceAtRevisionAsync(session, current, replacement, cancellationToken);
        if (replaced.ModifiedCount != 1)
            return new SeaweedFSUpdateConflict(current.Id);

        await storeOutboxWrites(
            session,
            [
                SeaweedFSInstanceChanges.Changed(
                    replacement,
                    current.IsActive ? SeaweedFSChangeOperations.Updated : SeaweedFSChangeOperations.Activated,
                    null),
            ],
            cancellationToken);
        return new SeaweedFSConfigured();
    }
}
