// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Mongo;
using Pole.Features.Functions.Domain;

namespace Pole.Features.Functions.Application.FunctionApps;

/// <summary>
///     Finds the group of a function app the caller can see, for the Mediator's resource-group check. An app outside
///     the read scope is reported with <see cref="NotFound" />, the feature's own 404. The app is also registered
///     under its resource type, so a Secret binding can target it as its consumer.
/// </summary>
internal sealed class FunctionAppGroupLocator(
    IMongoCollection<FunctionApp> functionApps
) : IResourceNameLocator<FunctionApp>
{
    public static ResourceNotFoundProblem NotFound { get; } = new(
        "function-apps.not-found",
        "Function App not found",
        "functionAppId");

    public static NamedResourceType Named { get; } = new(
        FunctionResourceDeployment.ResourceType.Value,
        FunctionsPermissions.Read,
        FunctionsPermissions.Write,
        "FunctionApp");

    public Task<string?> LocateAsync(
        TenantReadScope scope,
        string resourceId,
        CancellationToken cancellationToken) => functionApps
        .Find(FunctionAppFilters.VisibleById(scope, resourceId))
        .Project(app => (string?)app.ResourceGroupId)
        .FirstOrDefaultAsync(cancellationToken);

    public async Task<LocatedResource?> LocateByNameAsync(
        TenantReadScope scope,
        string name,
        CancellationToken cancellationToken) => await functionApps
        .Find(FunctionAppFilters.VisibleByName(scope, name))
        .Project(app => new LocatedResource(app.Id, app.ResourceGroupId))
        .FirstOrDefaultAsync(cancellationToken);
}
