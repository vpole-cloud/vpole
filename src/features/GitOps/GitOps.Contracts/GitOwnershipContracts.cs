// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;

namespace Pole.Features.GitOps.Contracts;

/// <summary>
///     Whether the scope's actor may change or remove a resource that a repository may own. Only the operation or approved
///     removal of the owning repository may do so with an owned resource; every actor may with any other one.
/// </summary>
public interface IGitOwnership
{
    Task<bool> AllowsApplyAsync(
        GitOwnedResourceRequest resource,
        IClientSessionHandle session,
        CancellationToken cancellationToken);

    Task<bool> AllowsRemovalAsync(
        GitOwnedResourceRequest resource,
        IClientSessionHandle session,
        CancellationToken cancellationToken);
}

public sealed record GitOwnedResourceRequest(
    string TenantId,
    string Kind,
    string ResourceId
);
