// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.SeaweedFS.Application.Mongo;
using Pole.Features.SeaweedFS.Domain;

namespace Pole.Features.SeaweedFS.Application.Services;

/// <summary>
///     Finds the group of a SeaweedFS instance the caller can see, for the Mediator's resource-group check. Buckets are
///     not group roots: their routes target the parent instance. An instance outside the read scope is reported with
///     <see cref="NotFound" />, the feature's own 404.
/// </summary>
internal sealed class SeaweedFSGroupLocator(
    IMongoCollection<SeaweedFSService> services
) : IResourceNameLocator<SeaweedFSService>
{
    public static ResourceNotFoundProblem NotFound { get; } = new(
        "seaweedfs.not-found",
        "SeaweedFS resource not found",
        "seaweedFSId");

    public Task<string?> LocateAsync(
        TenantReadScope scope,
        string resourceId,
        CancellationToken cancellationToken) => services
        .Find(SeaweedFSFilters.VisibleById(scope, resourceId))
        .Project(service => (string?)service.ResourceGroupId)
        .FirstOrDefaultAsync(cancellationToken);

    public async Task<LocatedResource?> LocateByNameAsync(
        TenantReadScope scope,
        string name,
        CancellationToken cancellationToken) => await services
        .Find(SeaweedFSFilters.VisibleByName(scope, name))
        .Project(service => new LocatedResource(service.Id, service.ResourceGroupId))
        .FirstOrDefaultAsync(cancellationToken);
}
