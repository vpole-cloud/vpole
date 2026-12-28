// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using MongoDB.Bson;
using Pole.Actors;
using Pole.Features.Backups.Application.Configuration;
using Pole.Features.Backups.Application.Destinations;
using Pole.Features.Backups.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Secrets.Contracts;
using Pole.Mediator;
using Pole.Workloads;

namespace Pole.Features.Backups.Application.Commands;

/// <summary>
///     The IDs that a Git source accepted for a new destination. Its credential binding is a declaration of its own, so
///     the command does not bind the keys. A user never gets this: a user's IDs come from the authorization.
/// </summary>
public sealed record AcceptedBackupDestinationCreation(
    string DestinationId,
    string ResourceGroupId,
    string IsolationScopeId,
    string CredentialSecretId
);

/// <summary>
///     Creates a destination. For a user it also lets the destination read the two credential keys, in the same
///     transaction. That shares the Secret, so the user needs to write it.
/// </summary>
[RequiresTenantPermission(BackupsPermissions.Write)]
public sealed record CreateBackupDestination(
    string TenantId,
    string Name,
    string ResourceGroup,
    string Endpoint,
    string Bucket,
    string Prefix,
    BackupStorageCredentials Credentials,
    string? IsolationScope = null,
    AcceptedBackupDestinationCreation? Accepted = null
) : IMediatorRequest<BackupCommandOutcome>, ITenantResourceCommand, ITenantResourceGroupByNameTarget,
    ITenantMultiResourceOperation, IBackupStorageCommand
{
    string ITenantResourceCommand.ResourceKind => BackupDeclarationKinds.Destination;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Apply;
    string ITenantResourceGroupByNameTarget.ResourceGroupName => ResourceGroup;
    IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets => [SecretTarget];

    internal ResourceTarget SecretTarget =>
        ResourceTarget.KnownByName(SecretResourceType.Id.Value, Credentials.Secret, ResourceAccess.Write);
}

public sealed class CreateBackupDestinationCommandValidator : AbstractValidator<CreateBackupDestination>
{
    public CreateBackupDestinationCommandValidator()
    {
        RuleFor(command => command.Name).NewBackupName();
        RuleFor(command => command.ResourceGroup).ExistingName("resource group");
        this.StorageRules();
    }
}

internal sealed class CreateBackupDestinationCommandHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    ResolveNamedIsolationScope resolveScope,
    BackupDestinationWrites writes,
    BackupCommandTransaction transaction
) : IMediatorOutcomeHandler<CreateBackupDestination, BackupCommandOutcome>
{
    public async Task<BackupCommandOutcome> HandleAsync(
        CreateBackupDestination command,
        CancellationToken cancellationToken)
    {
        BackupCredentialGrantPolicy credentialGrant;
        AcceptedBackupDestinationCreation accepted;
        // For a user the group and the Secret that were authorized; for Git those of its accepted plan. No name is looked
        // up again, because it can belong to another resource by now.
        if (authorizedNames.IdOf(command, actors.Current) is { } groupId &&
            authorizedNames.TargetIdOf(command, command.SecretTarget, actors.Current) is { } secretId)
        {
            if (await ScopeIdAsync(command, groupId, cancellationToken) is not { } scopeId)
                return new BackupCommandError(new BackupDestinationScopeUnavailable());
            accepted = new(ObjectId.GenerateNewId().ToString(), groupId, scopeId, secretId);
            credentialGrant = BackupCredentialGrantPolicy.GrantSelectedKeys;
        }
        else
        {
            accepted = command.Accepted ?? throw new InvalidOperationException(
                "An automation actor creates a backup destination only with the IDs that it accepted.");
            credentialGrant = BackupCredentialGrantPolicy.DeclaredSeparately;
        }

        var created = new NewBackupDestination(
            command.TenantId,
            accepted.DestinationId,
            command.Name,
            accepted.ResourceGroupId,
            accepted.IsolationScopeId,
            command.StorageWith(accepted.CredentialSecretId));
        return await transaction.RunAsync(
            async (session, token) => await writes.StoreAsync(created, credentialGrant, session, token) switch
            {
                BackupDestination destination => new StoredBackupChange(
                    destination,
                    BackupAudit.DestinationCreatedEntry(destination)),
                BackupDestinationNameAlreadyExists error => new BackupCommandError(error),
                BackupDestinationScopeUnavailable error => new BackupCommandError(error),
                BackupDestinationRegistrationConflict error => new BackupCommandError(error),
                BackupDestinationCredentialGrantDenied error => new BackupCommandError(error),
                BackupCredentialKeysMissing error => new BackupCommandError(error),
            },
            cancellationToken);
    }

    private async Task<string?> ScopeIdAsync(
        CreateBackupDestination command,
        string groupId,
        CancellationToken cancellationToken)
    {
        if (command.IsolationScope is { } name && !ResourceTechnicalName.IsValid(name))
            return null;
        return await resolveScope(
            new NamedIsolationScopeRequest(command.TenantId, groupId, command.IsolationScope),
            cancellationToken) is IsolationScopePlanningSnapshot scope
            ? scope.IsolationScopeId
            : null;
    }
}
