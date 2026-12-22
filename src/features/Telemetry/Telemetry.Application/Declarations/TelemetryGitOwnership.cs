// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.GitOps.Contracts;

namespace Pole.Features.Telemetry.Application.Declarations;

/// <summary>Refuses a user's change of a destination or binding that a GitOps source manages.</summary>
public sealed class TelemetryGitOwnership(
    IGitOpsMutations git,
    IActorContext actors
)
{
    /// <summary>A Git actor's authority was already checked when it entered the transaction.</summary>
    public async Task<bool> AllowsChangeAsync(
        AuthorizeGitResourceMutationRequest request,
        IClientSessionHandle session,
        CancellationToken ct) => actors.Current is GitOperationActor or GitRemovalActor ||
        await git.AuthorizeAsync(request, session, ct);
}
