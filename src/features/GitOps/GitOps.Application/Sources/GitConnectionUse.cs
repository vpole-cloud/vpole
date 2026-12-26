// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Application.Mongo;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;

namespace Pole.Features.GitOps.Application.Sources;

internal sealed class GitConnectionUse(
    IMongoCollection<RepositorySource> sources,
    ITenantContextAccessor caller,
    ITenantPermissionEvaluator permissions
)
{
    private const int NamedSources = 5;

    public async Task<EnsureNoGitSourceUsesConnectionOutcome> EnsureNoneAsync(
        GitConnectionUseRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var filter = GitRepositoryFilters.UsingConnection(request);
        var total = await sources.CountDocumentsAsync(session, filter, cancellationToken: cancellationToken);
        if (total == 0)
            return new NoGitSourceUsesConnection();
        if (!ReadsSources(request.TenantId))
            return new GitSourcesUseConnection(null);

        var first = await sources.Find(session, filter)
            .SortBy(item => item.Id)
            .Limit(NamedSources)
            .ToListAsync(cancellationToken);
        return new GitSourcesUseConnection(
            new GitConnectionSources(
                first.Select(item => new GitConnectionSource(
                        item.Id,
                        item.DisplayUrl,
                        item.Repository.ExternalRepositoryId,
                        item.Repository.Branch,
                        item.Repository.ManifestDirectory))
                    .ToArray(),
                total));
    }

    private bool ReadsSources(string tenant) => caller.Current is { } context &&
        string.Equals(context.TenantId, tenant, StringComparison.OrdinalIgnoreCase) &&
        permissions.Has(GitOpsPermissions.Read);
}
