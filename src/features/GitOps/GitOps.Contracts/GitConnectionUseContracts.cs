// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;

namespace Pole.Features.GitOps.Contracts;

public sealed record GitConnectionUseRequest(
    string TenantId,
    string Provider,
    string ConnectionId
);

public sealed record GitConnectionSource(
    string Id,
    string DisplayUrl,
    string ExternalRepositoryId,
    string Branch,
    string ManifestDirectory
);

/// <param name="Sources">The first sources; <paramref name="Total" /> counts all of them.</param>
public sealed record GitConnectionSources(
    IReadOnlyList<GitConnectionSource> Sources,
    long Total
);

public sealed record NoGitSourceUsesConnection;

/// <param name="Known">The sources, or null when the caller may not read them.</param>
public sealed record GitSourcesUseConnection(
    GitConnectionSources? Known
);

public union EnsureNoGitSourceUsesConnectionOutcome(NoGitSourceUsesConnection, GitSourcesUseConnection);

/// <summary>
///     Guards the deletion of a provider connection against sources that can still read through it. Call it in the
///     transaction that deletes the connection: a source that starts to use the connection writes it through
///     <see cref="IRepositorySnapshotProvider.FenceConnectionAsync" />, so one of the two transactions repeats.
/// </summary>
public delegate Task<EnsureNoGitSourceUsesConnectionOutcome> EnsureNoGitSourceUsesConnection(
    GitConnectionUseRequest request,
    IClientSessionHandle session,
    CancellationToken cancellationToken);
