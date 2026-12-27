// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Secrets.Application.Bindings;
using Pole.Features.Secrets.Domain;
using Pole.Features.Secrets.Events;
using Pole.Mediator;

namespace Pole.Features.Secrets.Application.Commands;

/// <summary>Changes the purpose and the keys of a Secret. Its stored values stay as they are.</summary>
[RequiresTenantPermission(SecretsPermissions.Write)]
public sealed record ConfigureSecret(
    string TenantId,
    string Name,
    string Purpose,
    ImmutableHashSet<string> Keys,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions = null,
    string? AcceptedSecretId = null
) : IMediatorRequest<SecretCommandOutcome>, ITenantResourceCommand, ITenantResourceByNameOperation<Secret>
{
    string ITenantResourceCommand.ResourceKind => SecretCommandRules.SecretKind;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Apply;
    string ITenantResourceByNameOperation.ResourceName => Name;
}

public sealed class ConfigureSecretValidator : AbstractValidator<ConfigureSecret>
{
    public ConfigureSecretValidator()
    {
        RuleFor(command => command.Purpose).SecretPurpose();
        RuleFor(command => command.Keys).SecretKeys();
    }
}

internal sealed class ConfigureSecretHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    IGitOwnership ownership,
    SecretBindingWrites writes,
    TimeProvider clock,
    SecretCommandTransaction transaction
) : IMediatorOutcomeHandler<ConfigureSecret, SecretCommandOutcome>
{
    public Task<SecretCommandOutcome> HandleAsync(ConfigureSecret command, CancellationToken cancellationToken)
    {
        var secretId = authorizedNames.IdOf(command, actors.Current) ?? command.AcceptedSecretId ??
            throw new InvalidOperationException("An automation actor configures only a Secret that it accepted.");
        return transaction.ChangeAsync(
            new SecretCommandTarget(command.TenantId, command.Name, secretId, command.ExpectedVersions),
            (
                current, session,
                token) => ConfigureAsync(command, current, session, token),
            cancellationToken);
    }

    private async Task<SecretCommandStep> ConfigureAsync(
        ConfigureSecret command,
        Secret current,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (current.Management is ProviderManagedSecret)
            return new SecretCommandError(new SecretManagedByProvider());
        if (!await ownership.AllowsApplyAsync(
                new GitOwnedResourceRequest(current.TenantId, SecretCommandRules.SecretKind, current.Id),
                session,
                cancellationToken))
            return new SecretCommandError(new SecretGitOwned());

        switch (current.UpdateDeclaredMetadata(command.Purpose, command.Keys, clock.GetUtcNow().UtcDateTime))
        {
            case SecretKeysInUse inUse:
                return new SecretCommandError(inUse);
            case Secret updated when updated != current:
                await writes.StoreAsync(updated, new SecretMetadataUpdated(), session, cancellationToken);
                return new StoredSecretChange(updated, SecretAudit.UpdatedEntry(current, updated));
            default:
                return new StoredSecretChange(current, null, Changed: false);
        }
    }
}
