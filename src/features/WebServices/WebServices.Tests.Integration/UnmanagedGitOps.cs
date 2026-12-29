// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.GitOps.Contracts;

namespace Pole.Features.WebServices.Tests.Integration;

/// <summary>No repository declares anything here, so every change is allowed.</summary>
internal sealed class UnmanagedGitOps : IGitOpsMutations, IGitOwnership
{
    public Task<bool> AllowsApplyAsync(
        GitOwnedResourceRequest resource,
        IClientSessionHandle session,
        CancellationToken cancellationToken) => Task.FromResult(true);

    public Task<bool> AllowsRemovalAsync(
        GitOwnedResourceRequest resource,
        IClientSessionHandle session,
        CancellationToken cancellationToken) => Task.FromResult(true);

    public Task<IReadOnlyDictionary<string, GitResourceStatus>> StatusesAsync(
        LoadGitResourceStatusesRequest request,
        CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, GitResourceStatus>>(new Dictionary<string, GitResourceStatus>());

    public Task<GitResourceStatus?> StatusAsync(LoadGitResourceStatusRequest request, CancellationToken ct) =>
        Task.FromResult<GitResourceStatus?>(null);

    public Task<bool> AuthorizeAsync(
        AuthorizeGitResourceMutationRequest request,
        IClientSessionHandle session,
        CancellationToken ct) => Task.FromResult(true);

    public Task<GitOperationResult> ExecuteAsync(
        GitOperation operation,
        Func<IClientSessionHandle, CancellationToken, Task<GitOperationResult>> mutation,
        CancellationToken ct) => throw new InvalidOperationException("Unexpected GitOps operation.");

    public Task<GitOperationResult?> BeginAsync(
        GitOperation operation,
        IClientSessionHandle session,
        CancellationToken ct) => throw new InvalidOperationException("Unexpected GitOps operation.");

    public Task<GitOperationResult> CompleteAsync(
        CompleteGitOperationRequest request,
        IClientSessionHandle session,
        CancellationToken ct) => throw new InvalidOperationException("Unexpected GitOps operation.");

    public Task<string?> ResolveAsync(
        ResolveGitResourceRequest request,
        IClientSessionHandle session,
        CancellationToken ct) => throw new InvalidOperationException("Unexpected GitOps reference resolution.");

    public Task<string?> ResolveAcceptedAsync(
        ResolveAcceptedGitReferenceRequest request,
        IClientSessionHandle session,
        CancellationToken ct) => throw new InvalidOperationException("Unexpected GitOps reference resolution.");

    public Task<PinGitReferenceOutcome> PinReferenceAsync(PinGitReferenceRequest request, CancellationToken ct) =>
        throw new InvalidOperationException("Unexpected GitOps reference pinning.");
}
