// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Secrets.Application.Bindings;
using Pole.Features.Secrets.Domain;
using Pole.Features.Secrets.Events;
using Pole.Mediator;

namespace Pole.Features.Secrets.Application.Commands;

/// <summary>The binding, and the version of its Secret, that an automation actor accepted for a removal.</summary>
public sealed record AcceptedSecretBindingRemoval(
    string BindingId,
    AcceptedSecretVersion Secret
);

/// <summary>
///     Takes the Secret away from a consumer, also while a running workload still uses it, so that access can be revoked at
///     once.
/// </summary>
[RequiresTenantPermission(SecretsPermissions.Write)]
public sealed record RemoveSecretBinding(
    string TenantId,
    string Secret,
    string Name,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions = null,
    AcceptedSecretBindingRemoval? Accepted = null
) : IMediatorRequest<SecretCommandOutcome>, ITenantResourceCommand, INamedSecretBindingOperation
{
    string ITenantResourceCommand.ResourceKind => SecretCommandRules.BindingKind;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Remove;
    string ITenantResourceByNameOperation.ResourceName => Secret;
    string INamedSecretBindingOperation.Binding => Name;
    bool INamedSecretBindingOperation.GivesKeys => false;
}

internal sealed class RemoveSecretBindingHandler(
    AuthorizedNames authorizedNames,
    AuthorizedSecretBindings authorizedBindings,
    IActorContext actors,
    IGitOwnership ownership,
    SecretBindingWrites writes,
    TimeProvider clock,
    SecretCommandTransaction transaction
) : IMediatorOutcomeHandler<RemoveSecretBinding, SecretCommandOutcome>
{
    public Task<SecretCommandOutcome> HandleAsync(RemoveSecretBinding command, CancellationToken cancellationToken)
    {
        var secretId = authorizedNames.IdOf(command, actors.Current) ?? command.Accepted?.Secret.SecretId ??
            throw new InvalidOperationException("An automation actor removes only a binding that it accepted.");
        var bindingId = authorizedBindings.IdOf(command, command.Accepted?.BindingId);
        return transaction.ChangeAsync(
            new SecretCommandTarget(
                command.TenantId,
                command.Secret,
                secretId,
                command.ExpectedVersions,
                command.Accepted?.Secret),
            (
                current, session,
                token) => current.Bindings.SingleOrDefault(item => item.Id == bindingId) is { } binding
                ? RemoveAsync(current, binding, session, token)
                : Task.FromResult<SecretCommandStep>(
                    new SecretCommandError(new SecretBindingNameNotFound(command.Name))),
            cancellationToken);
    }

    private async Task<SecretCommandStep> RemoveAsync(
        Secret current,
        SecretBinding binding,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (current.IsProvidersOwn(binding))
            return new SecretCommandError(new SecretManagedByProvider());
        if (!await ownership.AllowsRemovalAsync(
                new GitOwnedResourceRequest(current.TenantId, SecretCommandRules.BindingKind, binding.Id),
                session,
                cancellationToken))
            return new SecretCommandError(new SecretGitOwned());

        var detached = current.Detach(binding.Id, clock.GetUtcNow().UtcDateTime);
        await writes.StoreAsync(detached, new SecretBindingRemoved(binding.Id), session, cancellationToken);
        var consumer = await writes.ConsumerAsync(current, binding, session, cancellationToken);
        return new StoredSecretChange(
            detached,
            SecretAudit.BindingEntry(detached, binding, SecretAudit.Detached, consumer));
    }
}
