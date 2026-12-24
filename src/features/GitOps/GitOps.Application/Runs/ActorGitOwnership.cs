// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.GitOps.Contracts;

namespace Pole.Features.GitOps.Application.Runs;

internal sealed class ActorGitOwnership(
    IGitOpsMutations git,
    IActorContext actors
) : IGitOwnership
{
    public Task<bool> AllowsApplyAsync(
        GitOwnedResourceRequest resource,
        IClientSessionHandle session,
        CancellationToken cancellationToken) => git.AuthorizeAsync(
        new AuthorizeGitResourceMutationRequest(
            resource.TenantId,
            resource.Kind,
            resource.ResourceId,
            (actors.Current as GitOperationActor)?.Operation.Context),
        session,
        cancellationToken);
}
