// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;

namespace Pole.Features.GitOps.Application;

public sealed class RepositoryProviderRegistry(
    IEnumerable<IRepositorySnapshotProvider> providers
)
{
    private readonly IReadOnlyDictionary<string, IRepositorySnapshotProvider> _providers
        = providers.ToDictionary(provider => provider.Provider, StringComparer.Ordinal);

    public IRepositorySnapshotProvider? Find(string provider) => _providers.GetValueOrDefault(provider);

    /// <summary>
    ///     Call it in the transaction that stores <paramref name="location" /> in a source, after every check of the
    ///     versions that a plan pinned.
    /// </summary>
    public async Task<FenceRepositoryConnectionOutcome> FenceConnectionAsync(
        string tenantId,
        GitRepositoryLocation location,
        IClientSessionHandle session,
        CancellationToken cancellationToken) => Find(location.Provider) is { } provider
        ? await provider.FenceConnectionAsync(
            new RepositorySourceReference(tenantId, location.ConnectionId, location.ExternalRepositoryId),
            session,
            cancellationToken)
        : new RepositoryAccessDenied();
}
