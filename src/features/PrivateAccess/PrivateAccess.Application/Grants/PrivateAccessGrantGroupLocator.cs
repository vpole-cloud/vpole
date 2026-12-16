// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Core.Multitenancy;
using Pole.Features.PrivateAccess.Domain;

namespace Pole.Features.PrivateAccess.Application.Grants;

/// <summary>
///     Finds the group of a grant the caller can see: the group of its resource when it was created, also after the
///     grant is revoked or expired. A grant outside the read scope is reported with <see cref="NotFound" />.
/// </summary>
internal sealed class PrivateAccessGrantGroupLocator(
    IMongoCollection<PrivateAccessGrant> grants
) : IResourceGroupLocator<PrivateAccessGrant>
{
    public static ResourceNotFoundProblem NotFound { get; } = new(
        "private-access.grant-missing",
        "Grant was not found",
        "grantId");

    public Task<string?> LocateAsync(
        TenantReadScope scope,
        string resourceId,
        CancellationToken cancellationToken) => grants
        .Find(
            Builders<PrivateAccessGrant>.Filter.ForReadScope(scope) &
            Builders<PrivateAccessGrant>.Filter.Eq(grant => grant.Id, resourceId))
        .Project(grant => (string?)grant.ResourceGroupId)
        .FirstOrDefaultAsync(cancellationToken);
}
