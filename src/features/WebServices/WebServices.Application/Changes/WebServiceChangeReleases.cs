// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.WebServices.Application.Mongo;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application.Changes;

/// <summary>Reads at most <c>limit</c> releases with a revision below <c>before</c>, newest first.</summary>
public delegate Task<IReadOnlyList<WebServiceRelease>> ReadWebServiceReleases(
    string tenantId,
    string webServiceId,
    long? before,
    int limit,
    CancellationToken cancellationToken = default);

/// <summary>Tells which of the builds have a release.</summary>
public delegate Task<IReadOnlySet<string>> FindReleasedSourceBuilds(
    string tenantId,
    string webServiceId,
    IReadOnlyCollection<string> buildIds,
    CancellationToken cancellationToken = default);

/// <summary>Finds the release that has this ID or was made from the build with this ID.</summary>
public delegate Task<WebServiceRelease?> FindWebServiceChangeRelease(
    string tenantId,
    string webServiceId,
    string changeId,
    CancellationToken cancellationToken = default);

internal sealed class MongoWebServiceChangeReleases(
    IMongoCollection<WebServiceRelease> releases
)
{
    public async Task<IReadOnlyList<WebServiceRelease>> ReadAsync(
        string tenantId,
        string webServiceId,
        long? before,
        int limit,
        CancellationToken cancellationToken) => await releases
        .Find(WebServiceReleaseFilters.OlderThan(tenantId, webServiceId, before))
        .SortByDescending(item => item.ResourceRevision)
        .Limit(limit)
        .ToListAsync(cancellationToken);

    public async Task<IReadOnlySet<string>> FindBuildsAsync(
        string tenantId,
        string webServiceId,
        IReadOnlyCollection<string> buildIds,
        CancellationToken cancellationToken)
    {
        if (buildIds.Count == 0)
            return new HashSet<string>();
        var provenances = await releases.Find(WebServiceReleaseFilters.FromBuilds(tenantId, webServiceId, buildIds))
            .Project(item => item.Provenance)
            .ToListAsync(cancellationToken);
        return provenances.OfType<SourceBuildReleaseProvenance>()
            .Select(item => item.BuildJobId)
            .ToHashSet(StringComparer.Ordinal);
    }

    public async Task<WebServiceRelease?> FindAsync(
        string tenantId,
        string webServiceId,
        string changeId,
        CancellationToken cancellationToken) => ObjectId.TryParse(changeId, out var id)
        ? await releases.Find(WebServiceReleaseFilters.ByChange(tenantId, webServiceId, id.ToString()))
            .FirstOrDefaultAsync(cancellationToken)
        : null;
}
