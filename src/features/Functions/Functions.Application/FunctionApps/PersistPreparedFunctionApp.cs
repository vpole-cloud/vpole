// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Mongo;
using Pole.Features.Functions.Domain;

namespace Pole.Features.Functions.Application.FunctionApps;

public sealed record FunctionAppPrepared;

public union PersistPreparedFunctionAppOutcome(
    FunctionAppPrepared,
    FunctionAppNameTaken,
    FunctionRouteTaken);

public delegate Task<PersistPreparedFunctionAppOutcome> PersistPreparedFunctionApp(
    FunctionApp app,
    IClientSessionHandle session,
    CancellationToken cancellationToken);

internal sealed class MongoPersistPreparedFunctionApp(
    IMongoCollection<FunctionApp> functionApps,
    IMongoCollection<FunctionRouteBinding> functionRouteBindings
)
{
    /// <summary>
    ///     The name belongs to the tenant and is checked first; the route belongs to the whole installation. MongoDB ends
    ///     the transaction on a duplicate key, so the caller has to abort after either answer.
    /// </summary>
    public async Task<PersistPreparedFunctionAppOutcome> InvokeAsync(
        FunctionApp app,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (!session.IsInTransaction)
            throw new InvalidOperationException("Function App preparation requires an active transaction.");

        try
        {
            await functionApps.InsertOneAsync(session, app, cancellationToken: cancellationToken);
        }
        catch (Exception exception) when (MongoDuplicateKey.IsForIndex(
                                              exception,
                                              FunctionAppIndexes.TenantName,
                                              functionApps.CollectionNamespace.CollectionName))
        {
            return new FunctionAppNameTaken(app.Name);
        }

        try
        {
            await functionRouteBindings.InsertOneAsync(
                session,
                FunctionRouteBindingFactory.Reserve(app, app.CreatedAtUtc),
                cancellationToken: cancellationToken);
        }
        catch (Exception exception) when (MongoDuplicateKey.IsForIdIndex(
                                              exception,
                                              functionRouteBindings.CollectionNamespace.CollectionName))
        {
            return new FunctionRouteTaken(app.FunctionRoute);
        }

        return new FunctionAppPrepared();
    }
}
