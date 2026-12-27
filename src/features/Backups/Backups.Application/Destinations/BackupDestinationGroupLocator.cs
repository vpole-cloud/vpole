// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Backups.Application.Mongo;
using Pole.Features.Backups.Domain;
using Pole.Features.Core.Multitenancy;

namespace Pole.Features.Backups.Application.Destinations;

/// <summary>
///     Finds the group of a backup destination the caller can see, for the Mediator's resource-group check. A
///     destination outside the read scope is reported with <see cref="NotFound" />, the feature's own 404. It is also
///     registered under <see cref="BackupResourceTypes.Destination" />, so a Secret binding or a backup policy can
///     target it.
/// </summary>
internal sealed class BackupDestinationGroupLocator(
    IMongoCollection<BackupDestination> destinations
) : IResourceNameLocator<BackupDestination>
{
    public static ResourceNotFoundProblem NotFound { get; } = new(
        "backups.not-found",
        "Backup destination not found",
        "destinationId");

    public static NamedResourceType Named { get; } = new(
        BackupResourceTypes.Destination.Value,
        BackupsPermissions.Read,
        BackupsPermissions.Write,
        BackupDeclarationKinds.Destination);

    public Task<string?> LocateAsync(
        TenantReadScope scope,
        string resourceId,
        CancellationToken cancellationToken) => destinations
        .Find(BackupDestinationFilters.VisibleById(scope, resourceId))
        .Project(destination => (string?)destination.ResourceGroupId)
        .FirstOrDefaultAsync(cancellationToken);

    public async Task<LocatedResource?> LocateByNameAsync(
        TenantReadScope scope,
        string name,
        CancellationToken cancellationToken) => await destinations
        .Find(BackupDestinationFilters.VisibleByName(scope, name))
        .Project(destination => new LocatedResource(destination.Id, destination.ResourceGroupId))
        .FirstOrDefaultAsync(cancellationToken);
}
