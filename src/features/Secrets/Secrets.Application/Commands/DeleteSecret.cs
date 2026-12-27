// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Secrets.Application.Secrets;
using Pole.Features.Secrets.Domain;
using Pole.Mediator;

namespace Pole.Features.Secrets.Application.Commands;

/// <summary>Deletes a Secret with all its stored values. Its bindings must be gone first.</summary>
[RequiresTenantPermission(SecretsPermissions.Delete)]
public sealed record DeleteSecret(
    string TenantId,
    string Name,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions = null,
    AcceptedSecretVersion? Accepted = null
) : IMediatorRequest<SecretCommandOutcome>, ITenantResourceCommand, ITenantResourceByNameOperation<Secret>
{
    string ITenantResourceCommand.ResourceKind => SecretCommandRules.SecretKind;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Remove;
    string ITenantResourceByNameOperation.ResourceName => Name;
}

internal sealed class DeleteSecretCommandHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    IGitOwnership ownership,
    SecretDeletion deletion,
    SecretCommandTransaction transaction
) : IMediatorOutcomeHandler<DeleteSecret, SecretCommandOutcome>
{
    public Task<SecretCommandOutcome> HandleAsync(DeleteSecret command, CancellationToken cancellationToken)
    {
        var secretId = authorizedNames.IdOf(command, actors.Current) ?? command.Accepted?.SecretId ??
            throw new InvalidOperationException("An automation actor deletes only a Secret that it accepted.");
        return transaction.ChangeAsync(
            new SecretCommandTarget(
                command.TenantId,
                command.Name,
                secretId,
                command.ExpectedVersions,
                command.Accepted),
            DeleteAsync,
            cancellationToken);
    }

    private async Task<SecretCommandStep> DeleteAsync(
        Secret current,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (current.Management is ProviderManagedSecret)
            return new SecretCommandError(new SecretManagedByProvider());
        if (!await ownership.AllowsRemovalAsync(
                new GitOwnedResourceRequest(current.TenantId, SecretCommandRules.SecretKind, current.Id),
                session,
                cancellationToken))
            return new SecretCommandError(new SecretGitOwned());

        return await deletion.DeleteAsync(current, session, cancellationToken) switch
        {
            StoredSecretDeleted => new StoredSecretChange(current, SecretAudit.DeletedEntry(current)),
            SecretBindingsRemain error => new SecretCommandError(error),
            SecretRegistrationUnavailable error => new SecretCommandError(error),
        };
    }
}
