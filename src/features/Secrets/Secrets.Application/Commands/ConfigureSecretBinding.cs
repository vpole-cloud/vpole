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

/// <summary>The IDs that an automation actor accepted for an existing binding.</summary>
public sealed record AcceptedSecretBindingConfiguration(
    string SecretId,
    string BindingId
);

/// <summary>Changes which keys of a Secret the consumer of a binding gets, and under which names.</summary>
[RequiresTenantPermission(SecretsPermissions.Write)]
public sealed record ConfigureSecretBinding(
    string TenantId,
    string Secret,
    string Name,
    ImmutableDictionary<string, string> KeyMappings,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions = null,
    AcceptedSecretBindingConfiguration? Accepted = null
) : IMediatorRequest<SecretCommandOutcome>, ITenantResourceCommand, INamedSecretBindingOperation
{
    string ITenantResourceCommand.ResourceKind => SecretCommandRules.BindingKind;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Apply;
    string ITenantResourceByNameOperation.ResourceName => Secret;
    string INamedSecretBindingOperation.Binding => Name;
    bool INamedSecretBindingOperation.GivesKeys => true;
}

public sealed class ConfigureSecretBindingValidator : AbstractValidator<ConfigureSecretBinding>
{
    public ConfigureSecretBindingValidator()
    {
        RuleFor(command => command.KeyMappings).KeyMappings();
    }
}

internal sealed class ConfigureSecretBindingHandler(
    AuthorizedNames authorizedNames,
    AuthorizedSecretBindings authorizedBindings,
    IActorContext actors,
    IGitOwnership ownership,
    SecretBindingWrites writes,
    TimeProvider clock,
    SecretCommandTransaction transaction
) : IMediatorOutcomeHandler<ConfigureSecretBinding, SecretCommandOutcome>
{
    public Task<SecretCommandOutcome> HandleAsync(ConfigureSecretBinding command, CancellationToken cancellationToken)
    {
        var secretId = authorizedNames.IdOf(command, actors.Current) ?? command.Accepted?.SecretId ??
            throw new InvalidOperationException("An automation actor configures only a binding that it accepted.");
        var bindingId = authorizedBindings.IdOf(command, command.Accepted?.BindingId);
        return transaction.ChangeAsync(
            new SecretCommandTarget(command.TenantId, command.Secret, secretId, command.ExpectedVersions),
            (
                current, session,
                token) => current.Bindings.SingleOrDefault(item => item.Id == bindingId) is { } binding
                ? ConfigureAsync(command, current, binding, session, token)
                : Task.FromResult<SecretCommandStep>(
                    new SecretCommandError(new SecretBindingNameNotFound(command.Name))),
            cancellationToken);
    }

    private async Task<SecretCommandStep> ConfigureAsync(
        ConfigureSecretBinding command,
        Secret current,
        SecretBinding binding,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (current.IsProvidersOwn(binding))
            return new SecretCommandError(new SecretManagedByProvider());
        if (!await ownership.AllowsApplyAsync(
                new GitOwnedResourceRequest(current.TenantId, SecretCommandRules.BindingKind, binding.Id),
                session,
                cancellationToken))
            return new SecretCommandError(new SecretGitOwned());

        var mapped = current.MapBindingKeys(binding.Id, command.KeyMappings, clock.GetUtcNow().UtcDateTime);
        if (mapped is not Secret updated)
            return mapped switch
            {
                SecretBindingSharingDenied error => new SecretCommandError(error),
                UnknownSecretBindingKeys error => new SecretCommandError(error),
                SecretBindingKeysInUse error => new SecretCommandError(error),
                Secret => throw new InvalidOperationException("The keys were mapped."),
            };
        if (updated == current)
            return new StoredSecretChange(current, null, Changed: false);
        if (await writes.AdmitAsync(current, binding, session, cancellationToken) is not { } consumer)
            return new SecretCommandError(new SecretConsumerUnavailable());

        await writes.StoreAsync(updated, new SecretBindingAdded(binding.Id), session, cancellationToken);
        return new StoredSecretChange(updated, SecretAudit.BindingUpdatedEntry(updated, binding, consumer));
    }
}
