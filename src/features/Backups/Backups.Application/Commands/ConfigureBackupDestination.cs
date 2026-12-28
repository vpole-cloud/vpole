// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Backups.Application.Destinations;
using Pole.Features.Backups.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Secrets.Contracts;
using Pole.Mediator;

namespace Pole.Features.Backups.Application.Commands;

/// <summary>The IDs that an automation actor accepted for an existing destination.</summary>
public sealed record AcceptedBackupDestination(
    string DestinationId,
    string CredentialSecretId
);

/// <summary>
///     States what a destination should be. All of it is fixed since the creation, because its archives depend on it: the
///     same values change nothing, and another value is refused with the name of its field. The group and the scope never
///     change, so the command does not name them. New credentials are new values of the same Secret.
/// </summary>
[RequiresTenantPermission(BackupsPermissions.Write)]
public sealed record ConfigureBackupDestination(
    string TenantId,
    string Name,
    string Endpoint,
    string Bucket,
    string Prefix,
    BackupStorageCredentials Credentials,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions = null,
    AcceptedBackupDestination? Accepted = null
) : IMediatorRequest<BackupCommandOutcome>, ITenantResourceCommand, ITenantResourceByNameOperation<BackupDestination>,
    ITenantMultiResourceOperation, IBackupStorageCommand
{
    string ITenantResourceCommand.ResourceKind => BackupDeclarationKinds.Destination;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Apply;
    string ITenantResourceByNameOperation.ResourceName => Name;
    IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets => [SecretTarget];

    /// <summary>The Secret is only compared, so reading it is enough.</summary>
    internal ResourceTarget SecretTarget =>
        ResourceTarget.KnownByName(SecretResourceType.Id.Value, Credentials.Secret, ResourceAccess.Read);
}

public sealed class ConfigureBackupDestinationCommandValidator : AbstractValidator<ConfigureBackupDestination>
{
    public ConfigureBackupDestinationCommandValidator() => this.StorageRules();
}

internal sealed class ConfigureBackupDestinationCommandHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    IMongoCollection<BackupDestination> destinations,
    IGitOwnership ownership,
    BackupCommandTransaction transaction
) : IMediatorOutcomeHandler<ConfigureBackupDestination, BackupCommandOutcome>
{
    public Task<BackupCommandOutcome> HandleAsync(
        ConfigureBackupDestination command,
        CancellationToken cancellationToken)
    {
        var accepted = Resolve(command, actors.Current);
        var storage = command.StorageWith(accepted.CredentialSecretId);
        return transaction.ChangeAsync(
            new BackupCommandTarget(
                command.TenantId,
                BackupDeclarationKinds.Destination,
                command.Name,
                accepted.DestinationId,
                command.ExpectedVersions),
            destinations,
            async (
                current, session,
                token) =>
            {
                if (!await ownership.AllowsApplyAsync(
                        new GitOwnedResourceRequest(current.TenantId, BackupDeclarationKinds.Destination, current.Id),
                        session,
                        token))
                    return new BackupCommandError(new BackupDestinationGitOwned());
                return ChangedField(current.Storage, storage) is { } field
                    ? new BackupCommandError(new BackupDestinationFieldFixed(field))
                    : new StoredBackupChange(current, null);
            },
            cancellationToken);
    }

    private AcceptedBackupDestination Resolve(ConfigureBackupDestination command, Actor actor) =>
        authorizedNames.IdOf(command, actor) is { } destinationId &&
        authorizedNames.TargetIdOf(command, command.SecretTarget, actor) is { } secretId
            ? new AcceptedBackupDestination(destinationId, secretId)
            : command.Accepted ?? throw new InvalidOperationException(
                "An automation actor configures a backup destination only with the IDs that it accepted.");

    private static string? ChangedField(BackupStorage current, BackupStorage desired) =>
        current.Endpoint != desired.Endpoint ? "endpoint" :
        current.Bucket != desired.Bucket ? "bucket" :
        current.Prefix != desired.Prefix ? "prefix" :
        current.CredentialSecretId != desired.CredentialSecretId ? "credentials.secret" :
        current.AccessKeyIdKey != desired.AccessKeyIdKey ? "credentials.accessKeyIdKey" :
        current.SecretAccessKeyKey != desired.SecretAccessKeyKey ? "credentials.secretAccessKeyKey" : null;
}
