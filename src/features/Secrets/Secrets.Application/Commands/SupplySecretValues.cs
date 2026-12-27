// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Secrets.Application.Values;
using Pole.Features.Secrets.Domain;
using Pole.Mediator;

namespace Pole.Features.Secrets.Application.Commands;

/// <summary>
///     Stores new values of a Secret. Only a user can: the command is not an <see cref="ITenantResourceCommand" />, so the
///     pipeline refuses it for every automation actor. The sender must say which version it replaces, because nobody can
///     read the old values to restore them.
/// </summary>
[RequiresTenantPermission(SecretsPermissions.Write)]
public sealed record SupplySecretValues(
    string TenantId,
    string Name,
    SecretValues Values,
    ImmutableHashSet<ResourceVersion> ExpectedVersions
) : IMediatorRequest<SecretCommandOutcome>, ITenantResourceByNameOperation<Secret>
{
    string ITenantResourceByNameOperation.ResourceName => Name;
}

public sealed class SupplySecretValuesValidator : AbstractValidator<SupplySecretValues>
{
    public SupplySecretValuesValidator()
    {
        RuleFor(command => command.Values).StorableValues();
        RuleFor(command => command.ExpectedVersions).NotNull();
    }
}

internal sealed class SupplySecretValuesHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    SecretRotation rotation,
    SecretCommandTransaction transaction
) : IMediatorOutcomeHandler<SupplySecretValues, SecretCommandOutcome>
{
    public Task<SecretCommandOutcome> HandleAsync(SupplySecretValues command, CancellationToken cancellationToken)
    {
        var secretId = authorizedNames.IdOf(command, actors.Current) ??
            throw new InvalidOperationException("Only a user supplies the values of a Secret.");
        return transaction.ChangeAsync(
            new SecretCommandTarget(command.TenantId, command.Name, secretId, command.ExpectedVersions),
            async (
                current, session,
                token) => await rotation.StoreAsync(current, command.Values, session, token) switch
            {
                Secret rotated => new StoredSecretChange(rotated, SecretAudit.RotatedEntry(current, rotated)),
                SecretManagedByProvider error => new SecretCommandError(error),
                SecretKeysInUse error => new SecretCommandError(error),
                SecretDeclaredKeysRequired error => new SecretCommandError(error),
                SecretEncryptionFailed error => new SecretCommandError(error),
            },
            cancellationToken);
    }
}
