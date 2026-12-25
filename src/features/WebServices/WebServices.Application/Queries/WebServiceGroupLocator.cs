// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.WebServices.Application.Mongo;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application.Queries;

/// <summary>
///     Finds the group of a web service the caller can see, for the Mediator's resource-group check. A service
///     outside the read scope is reported with <see cref="NotFound" />, the feature's own 404.
/// </summary>
internal sealed class WebServiceGroupLocator(
    IMongoCollection<WebService> webServices
) : IResourceNameLocator<WebService>
{
    public static ResourceNotFoundProblem NotFound { get; } = new(
        "web-services.not-found",
        "Web service not found",
        "webServiceId");

    public Task<string?> LocateAsync(
        TenantReadScope scope,
        string resourceId,
        CancellationToken cancellationToken) => webServices
        .Find(WebServiceFilters.VisibleById(scope, resourceId))
        .Project(service => (string?)service.ResourceGroupId)
        .FirstOrDefaultAsync(cancellationToken);

    public async Task<LocatedResource?> LocateByNameAsync(
        TenantReadScope scope,
        string name,
        CancellationToken cancellationToken) => await webServices
        .Find(WebServiceFilters.VisibleByName(scope, name))
        .Project(service => new LocatedResource(service.Id, service.ResourceGroupId))
        .FirstOrDefaultAsync(cancellationToken);
}
