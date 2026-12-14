// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.WebServices.Application.Mongo;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application.Queries;

/// <summary>
///     A user-facing read by ID. A WebService outside the caller's read scope is indistinguishable from a
///     missing one. Workers and reconciliation use <see cref="LoadWebServiceById" /> instead.
/// </summary>
public delegate Task<WebService?> LoadVisibleWebServiceById(
    TenantReadScope scope,
    string webServiceId,
    CancellationToken cancellationToken = default);

internal sealed class MongoLoadVisibleWebServiceById(
    IMongoCollection<WebService> webServices
)
{
    public async Task<WebService?> InvokeAsync(
        TenantReadScope scope,
        string webServiceId,
        CancellationToken cancellationToken = default) => await webServices
        .Find(WebServiceFilters.VisibleById(scope, webServiceId))
        .FirstOrDefaultAsync(cancellationToken);
}
