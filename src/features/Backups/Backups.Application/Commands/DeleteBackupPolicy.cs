// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Backups.Application.Policies;
using Pole.Features.Backups.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Mediator;

namespace Pole.Features.Backups.Application.Commands;

/// <summary>
///     Stops the backups of a database. The policy disappears after its running copies finish. The archive stays and can
///     be restored.
/// </summary>
[RequiresTenantPermission(BackupsPermissions.Delete)]
public sealed record DeleteBackupPolicy(
    string TenantId,
    string Name,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions = null,
    AcceptedBackupVersion? Accepted = null
) : IMediatorRequest<BackupCommandOutcome>, ITenantResourceCommand, ITenantResourceByNameOperation<BackupPolicy>
{
    string ITenantResourceCommand.ResourceKind => BackupDeclarationKinds.Policy;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Remove;
    string ITenantResourceByNameOperation.ResourceName => Name;
}

internal sealed class DeleteBackupPolicyCommandHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    IMongoCollection<BackupPolicy> policies,
    IGitOwnership ownership,
    BeginBackupPolicyDeletion deletion,
    BackupAuditTrail audit,
    BackupCommandTransaction transaction
) : IMediatorOutcomeHandler<DeleteBackupPolicy, BackupCommandOutcome>
{
    public Task<BackupCommandOutcome> HandleAsync(DeleteBackupPolicy command, CancellationToken cancellationToken)
    {
        var policyId = authorizedNames.IdOf(command, actors.Current) ?? command.Accepted?.Id ??
            throw new InvalidOperationException("An automation actor deletes only a backup policy that it accepted.");
        return transaction.ChangeAsync(
            new BackupCommandTarget(
                command.TenantId,
                BackupDeclarationKinds.Policy,
                command.Name,
                policyId,
                command.ExpectedVersions,
                command.Accepted),
            policies,
            DeleteAsync,
            cancellationToken);
    }

    private async Task<BackupCommandStep> DeleteAsync(
        BackupPolicy current,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (!await ownership.AllowsRemovalAsync(
                new GitOwnedResourceRequest(current.TenantId, BackupDeclarationKinds.Policy, current.Id),
                session,
                cancellationToken))
            return new BackupCommandError(new BackupPolicyGitOwned());

        // A repeated request finds the policy stopping and changes nothing.
        return await deletion.StopAsync(current, session, cancellationToken) is { } stopping
            ? new StoredBackupChange(
                stopping,
                await audit.PolicyDeletionRequestedAsync(stopping, session, cancellationToken))
            : new StoredBackupChange(current, null);
    }
}
