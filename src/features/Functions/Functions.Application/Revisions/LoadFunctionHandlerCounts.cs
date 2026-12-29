// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Driver;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Mongo;
using Pole.Features.Functions.Domain;

namespace Pole.Features.Functions.Application.Revisions;

/// <summary>
///     The handler counts by app ID, for apps of one tenant. They describe the active revision of an app, or its
///     newest one when none is active. An app without a revision is left out.
/// </summary>
public delegate Task<ImmutableDictionary<string, FunctionHandlerCountsDto>> LoadFunctionHandlerCounts(
    string tenantId,
    IReadOnlyCollection<FunctionApp> functionApps,
    CancellationToken cancellationToken = default);

internal sealed class MongoLoadFunctionHandlerCounts(
    IMongoCollection<FunctionRevision> functionRevisions
)
{
    public async Task<ImmutableDictionary<string, FunctionHandlerCountsDto>> InvokeAsync(
        string tenantId,
        IReadOnlyCollection<FunctionApp> functionApps,
        CancellationToken cancellationToken = default)
    {
        var configured = functionApps.Where(app => app.ActiveRevisionId is not null || app.NextRevisionNumber > 1)
            .ToArray();
        if (configured.Length == 0)
            return ImmutableDictionary<string, FunctionHandlerCountsDto>.Empty;

        // Without the rest of the configuration, which can be large and is not needed here.
        var revisions = await functionRevisions.Find(FunctionRevisionFilters.ShownInList(tenantId, configured))
            .Project(revision => new
            {
                revision.Id,
                revision.FunctionAppId,
                revision.RevisionNumber,
                revision.Spec.Handlers,
            })
            .ToListAsync(cancellationToken);
        var activeIds = configured.Select(app => app.ActiveRevisionId).ToHashSet(StringComparer.Ordinal);
        return revisions.ToImmutableDictionary(
            revision => revision.FunctionAppId,
            revision => FunctionHandlerCountsDto.Create(
                revision.RevisionNumber,
                activeIds.Contains(revision.Id),
                revision.Handlers));
    }
}
