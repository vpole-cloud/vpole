// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Backups.Application.Mongo;
using Pole.Features.Backups.Domain;
using Pole.Features.Core.Multitenancy;

namespace Pole.Features.Backups.Application.Policies;

/// <summary>
///     Finds the group of a backup policy the caller can see: the group stored when it was created, also while it
///     stops. A policy outside the read scope is reported with <see cref="NotFound" />, the feature's own 404.
/// </summary>
internal sealed class BackupPolicyGroupLocator(
    IMongoCollection<BackupPolicy> policies
) : IResourceNameLocator<BackupPolicy>
{
    public static ResourceNotFoundProblem NotFound { get; } = new(
        "backups.not-found",
        "Backup policy not found",
        "policyId");

    public Task<string?> LocateAsync(
        TenantReadScope scope,
        string resourceId,
        CancellationToken cancellationToken) => policies.Find(BackupsPolicyFilters.VisibleById(scope, resourceId))
        .Project(policy => (string?)policy.ResourceGroupId)
        .FirstOrDefaultAsync(cancellationToken);

    public async Task<LocatedResource?> LocateByNameAsync(
        TenantReadScope scope,
        string name,
        CancellationToken cancellationToken) => await policies.Find(BackupsPolicyFilters.VisibleByName(scope, name))
        .Project(policy => new LocatedResource(policy.Id, policy.ResourceGroupId))
        .FirstOrDefaultAsync(cancellationToken);
}
