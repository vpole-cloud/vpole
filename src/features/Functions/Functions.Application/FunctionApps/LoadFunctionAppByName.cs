// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Functions.Application.Mongo;
using Pole.Features.Functions.Domain;

namespace Pole.Features.Functions.Application.FunctionApps;

public delegate Task<FunctionApp?> LoadFunctionAppByName(
    string tenantId,
    string name,
    CancellationToken cancellationToken);

internal sealed class MongoLoadFunctionAppByName(
    IMongoCollection<FunctionApp> functionApps
)
{
    public async Task<FunctionApp?> InvokeAsync(
        string tenantId,
        string name,
        CancellationToken cancellationToken) => await functionApps.Find(FunctionAppFilters.ByName(tenantId, name))
        .FirstOrDefaultAsync(cancellationToken);
}
