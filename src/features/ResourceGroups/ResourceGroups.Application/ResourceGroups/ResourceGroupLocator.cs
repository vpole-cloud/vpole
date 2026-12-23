// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceGroups.Application.Mongo;
using Pole.Features.ResourceGroups.Domain;

namespace Pole.Features.ResourceGroups.Application.ResourceGroups;

/// <summary>
///     Finds a resource group the caller can see, for the Mediator's resource-group check: a group is its own group.
///     Its isolation scopes, runtime cells and registered resources are reached through it. A group outside the
///     read scope is reported with <see cref="NotFound" />, the feature's own 404.
/// </summary>
internal sealed class ResourceGroupLocator(
    IMongoCollection<ResourceGroup> resourceGroups
) : IResourceNameLocator<ResourceGroup>
{
    public static ResourceNotFoundProblem NotFound { get; } = new(
        "resource-groups.not-found",
        "Resource group not found",
        "resourceGroupId");

    public Task<string?> LocateAsync(
        TenantReadScope scope,
        string resourceId,
        CancellationToken cancellationToken) => resourceGroups
        .Find(ResourceGroupFilters.VisibleById(scope, resourceId))
        .Project(group => (string?)group.Id)
        .FirstOrDefaultAsync(cancellationToken);

    public async Task<LocatedResource?> LocateByNameAsync(
        TenantReadScope scope,
        string name,
        CancellationToken cancellationToken) => await resourceGroups
        .Find(ResourceGroupFilters.VisibleByName(scope, name))
        .Project(group => new LocatedResource(group.Id, group.Id))
        .FirstOrDefaultAsync(cancellationToken);
}
