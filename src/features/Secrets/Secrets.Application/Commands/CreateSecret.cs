// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using MongoDB.Bson;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Secrets.Application.Secrets;
using Pole.Features.Secrets.Application.Values;
using Pole.Features.Secrets.Domain;
using Pole.Mediator;
using Pole.Workloads;

namespace Pole.Features.Secrets.Application.Commands;

/// <summary>The IDs that an automation actor accepted for a new Secret.</summary>
public sealed record AcceptedSecretCreation(
    string SecretId,
    string ResourceGroupId,
    string IsolationScopeId
);

/// <summary>
///     Creates a Secret with its keys. A user gives the values with it. Without values the Secret waits for
///     <see cref="SupplySecretValues" />, which is how a repository creates one: a manifest never holds a value.
/// </summary>
[RequiresTenantPermission(SecretsPermissions.Write)]
public sealed record CreateSecret(
    string TenantId,
    string Name,
    string ResourceGroup,
    string Purpose,
    ImmutableHashSet<string> Keys,
    SecretValues? Values = null,
    string? IsolationScope = null,
    AcceptedSecretCreation? Accepted = null
) : IMediatorRequest<SecretCommandOutcome>, ITenantResourceCommand, ITenantResourceGroupByNameTarget
{
    string ITenantResourceCommand.ResourceKind => SecretCommandRules.SecretKind;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Apply;
    string ITenantResourceGroupByNameTarget.ResourceGroupName => ResourceGroup;
}

public sealed class CreateSecretCommandValidator : AbstractValidator<CreateSecret>
{
    public CreateSecretCommandValidator()
    {
        RuleFor(command => command.Name).NewSecretName();
        RuleFor(command => command.ResourceGroup).NotEmpty();
        RuleFor(command => command.Purpose).SecretPurpose();
        RuleFor(command => command.Keys).SecretKeys();
        When(
            command => command.Values is not null,
            () =>
            {
                RuleFor(command => command.Values!).StorableValues();
                RuleFor(command => command.Values!)
                    .Must((command, values) => command.Keys is null || command.Keys.SetEquals(values.Keys))
                    .WithMessage("Give exactly one value for each key.");
            });
    }
}

internal sealed class CreateSecretCommandHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    ResolveNamedIsolationScope resolveScope,
    EncryptSecretVersion encrypt,
    SecretCreation creation,
    TimeProvider clock,
    SecretCommandTransaction transaction
) : IMediatorOutcomeHandler<CreateSecret, SecretCommandOutcome>
{
    public async Task<SecretCommandOutcome> HandleAsync(CreateSecret command, CancellationToken cancellationToken)
    {
        if (await ResolveAsync(command, cancellationToken) is not { } accepted)
            return new SecretCommandError(new SecretScopeUnavailable());

        var secret = NewSecret(command, accepted);
        SecretVersion? version = null;
        if (command.Values is { } values)
        {
            if (await encrypt(secret, values, cancellationToken) is not SecretVersion encrypted)
                return new SecretCommandError(new SecretEncryptionFailed());
            version = encrypted;
        }

        return await transaction.RunAsync(
            async (session, token) => await creation.CreateAsync(secret, version, session, token) switch
            {
                Secret created => new StoredSecretChange(created, SecretAudit.CreatedEntry(created)),
                SecretNameAlreadyExists error => new SecretCommandError(error),
                SecretScopeUnavailable error => new SecretCommandError(error),
                SecretRegistrationUnavailable error => new SecretCommandError(error),
            },
            cancellationToken);
    }

    /// <summary>
    ///     The group that was authorized: for a user by role, for Git by its accepted plan. Null when the group has no
    ///     isolation scope with the given name.
    /// </summary>
    private async Task<AcceptedSecretCreation?> ResolveAsync(CreateSecret command, CancellationToken cancellationToken)
    {
        if (authorizedNames.IdOf(command, actors.Current) is not { } groupId)
            return command.Values is not null
                ? throw new InvalidOperationException("Only a user supplies the values of a Secret.")
                : command.Accepted ?? throw new InvalidOperationException(
                    "An automation actor creates a Secret only with the IDs that it accepted.");
        if (command.IsolationScope is { } name && !ResourceTechnicalName.IsValid(name))
            return null;

        return await resolveScope(
            new NamedIsolationScopeRequest(command.TenantId, groupId, command.IsolationScope),
            cancellationToken) is IsolationScopePlanningSnapshot scope
            ? new AcceptedSecretCreation(ObjectId.GenerateNewId().ToString(), groupId, scope.IsolationScopeId)
            : null;
    }

    private Secret NewSecret(CreateSecret command, AcceptedSecretCreation accepted)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        return command.Values is null
            ? SecretFactory.CreateMetadata(
                accepted.SecretId,
                command.TenantId,
                accepted.ResourceGroupId,
                accepted.IsolationScopeId,
                command.Name,
                command.Purpose,
                command.Keys,
                now)
            : SecretFactory.Create(
                accepted.SecretId,
                command.TenantId,
                accepted.ResourceGroupId,
                accepted.IsolationScopeId,
                command.Name,
                command.Purpose,
                command.Keys,
                now);
    }
}
