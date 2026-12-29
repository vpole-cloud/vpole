// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Functions.Application.Mongo;
using Pole.Features.Functions.Domain;

namespace Pole.Features.Functions.Application.FunctionApps;

/// <summary>
///     The app inside the transaction, or null when a command, a promotion or a failure changed it after
///     <paramref name="read" />. A Git run fences the app in the same transaction, which is no change.
/// </summary>
public delegate Task<FunctionApp?> ReloadFunctionApp(
    FunctionApp read,
    IClientSessionHandle session,
    CancellationToken cancellationToken);

internal sealed class MongoReloadFunctionApp(
    IMongoCollection<FunctionApp> functionApps
)
{
    public async Task<FunctionApp?> InvokeAsync(
        FunctionApp read,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (!session.IsInTransaction)
            throw new InvalidOperationException("A repeated Function App read requires an active transaction.");

        var current = await functionApps.Find(session, FunctionAppFilters.ByTenantAndId(read.TenantId, read.Id))
            .FirstOrDefaultAsync(cancellationToken);
        return current is not null && current.NextRevisionNumber == read.NextRevisionNumber &&
            current.ActiveRevisionId == read.ActiveRevisionId && current.PendingRevisionId == read.PendingRevisionId &&
            current.DesiredState == read.DesiredState && current.AdmittedQuota == read.AdmittedQuota
                ? current
                : null;
    }
}
