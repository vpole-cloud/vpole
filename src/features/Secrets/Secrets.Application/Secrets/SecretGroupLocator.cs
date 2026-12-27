// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Secrets.Application.Mongo;
using Pole.Features.Secrets.Domain;

namespace Pole.Features.Secrets.Application.Secrets;

/// <summary>
///     Finds the group of a Secret the caller can see, for the Mediator's resource-group check. A Secret outside the
///     read scope is reported with <see cref="NotFound" />, the feature's own 404.
/// </summary>
internal sealed class SecretGroupLocator(
    IMongoCollection<Secret> secrets
) : IResourceNameLocator<Secret>
{
    public static ResourceNotFoundProblem NotFound { get; } = new("secrets.not-found", "Secret not found", "secretId");

    public Task<string?> LocateAsync(
        TenantReadScope scope,
        string resourceId,
        CancellationToken cancellationToken) => secrets.Find(SecretFilters.VisibleById(scope, resourceId))
        .Project(secret => (string?)secret.ResourceGroupId)
        .FirstOrDefaultAsync(cancellationToken);

    public async Task<LocatedResource?> LocateByNameAsync(
        TenantReadScope scope,
        string name,
        CancellationToken cancellationToken) => await secrets.Find(SecretFilters.VisibleByName(scope, name))
        .Project(secret => new LocatedResource(secret.Id, secret.ResourceGroupId))
        .FirstOrDefaultAsync(cancellationToken);
}
