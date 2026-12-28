// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Backups.Application.Destinations;
using Pole.Features.Backups.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Mediator;

namespace Pole.Features.Backups.Application.Commands;

/// <summary>
///     Removes a destination that no archive refers to. The files in the bucket stay. While an archive refers to it, also
///     an old one, the command is refused: the archive has to be forgotten first, which is an operation of its own.
/// </summary>
[RequiresTenantPermission(BackupsPermissions.Delete)]
public sealed record DeleteBackupDestination(
    string TenantId,
    string Name,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions = null,
    AcceptedBackupVersion? Accepted = null
) : IMediatorRequest<BackupCommandOutcome>, ITenantResourceCommand, ITenantResourceByNameOperation<BackupDestination>
{
    string ITenantResourceCommand.ResourceKind => BackupDeclarationKinds.Destination;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Remove;
    string ITenantResourceByNameOperation.ResourceName => Name;
}

internal sealed class DeleteBackupDestinationCommandHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    IMongoCollection<BackupDestination> destinations,
    IGitOwnership ownership,
    BackupDestinationDeletion deletion,
    BackupCommandTransaction transaction
) : IMediatorOutcomeHandler<DeleteBackupDestination, BackupCommandOutcome>
{
    public Task<BackupCommandOutcome> HandleAsync(DeleteBackupDestination command, CancellationToken cancellationToken)
    {
        var destinationId = authorizedNames.IdOf(command, actors.Current) ?? command.Accepted?.Id ??
            throw new InvalidOperationException(
                "An automation actor deletes only a backup destination that it accepted.");
        return transaction.ChangeAsync(
            new BackupCommandTarget(
                command.TenantId,
                BackupDeclarationKinds.Destination,
                command.Name,
                destinationId,
                command.ExpectedVersions,
                command.Accepted),
            destinations,
            DeleteAsync,
            cancellationToken);
    }

    private async Task<BackupCommandStep> DeleteAsync(
        BackupDestination current,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (!await ownership.AllowsRemovalAsync(
                new GitOwnedResourceRequest(current.TenantId, BackupDeclarationKinds.Destination, current.Id),
                session,
                cancellationToken))
            return new BackupCommandError(new BackupDestinationGitOwned());

        return await deletion.RemoveAsync(current, session, cancellationToken) switch
        {
            BackupDestinationDeleted => new StoredBackupChange(current, BackupAudit.DestinationDeletedEntry(current)),
            BackupDestinationInUse error => new BackupCommandError(error),
            BackupDestinationCleanupPending error => new BackupCommandError(error),
            BackupDestinationRegistrationConflict error => new BackupCommandError(error),
        };
    }
}
