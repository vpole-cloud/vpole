// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Secrets.Application.Bindings;
using Pole.Features.Secrets.Application.Mongo;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Secrets.Domain;
using Pole.Features.Secrets.Events;
using Pole.Features.Secrets.Primitives;
using Pole.Mediator;
using Pole.Workloads;

namespace Pole.Features.Secrets.Application.Commands;

/// <summary>The IDs that an automation actor accepted for a new binding.</summary>
public sealed record AcceptedSecretBinding(
    string BindingId,
    string SecretId,
    AuthorizedResource Consumer
);

/// <summary>Lets a consumer use a Secret. Without key mappings the consumer gets every key under its own name.</summary>
[RequiresTenantPermission(SecretsPermissions.Write)]
public sealed record BindSecret(
    string TenantId,
    string Secret,
    string Name,
    ResourceReference Consumer,
    ImmutableDictionary<string, string> KeyMappings,
    SecretBindingUsage Usage = SecretBindingUsage.Runtime,
    ImmutableHashSet<ResourceVersion>? ExpectedVersions = null,
    AcceptedSecretBinding? Accepted = null
) : IMediatorRequest<SecretCommandOutcome>, ITenantResourceCommand, ITenantResourceByNameOperation<Secret>,
    ITenantMultiResourceOperation, ITenantStoredTargetsOperation
{
    string ITenantResourceCommand.ResourceKind => SecretCommandRules.BindingKind;
    string ITenantResourceCommand.ResourceName => Name;
    ResourceCommandEffect ITenantResourceCommand.Effect => ResourceCommandEffect.Apply;
    string ITenantResourceByNameOperation.ResourceName => Secret;
    IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets => [ConsumerTarget];

    /// <summary>Binding changes what the consumer's workload gets, so it needs write access to the consumer.</summary>
    internal ResourceTarget ConsumerTarget => ResourceTarget.ByKind(Consumer, ResourceAccess.Write, "consumer.kind");
}

public sealed class BindSecretCommandValidator : AbstractValidator<BindSecret>
{
    public BindSecretCommandValidator()
    {
        RuleFor(command => command.Name).NewSecretName();
        RuleFor(command => command.Consumer).NotNull();
        When(
            command => command.Consumer is not null,
            () => RuleFor(command => command.Consumer.Name)
                .Must(SecretCommandRules.IsText)
                .WithMessage("The consumer needs a name."));
        RuleFor(command => command.KeyMappings).KeyMappings();
        RuleFor(command => command.Usage).IsInEnum();
    }
}

/// <summary>Sharing a credential that a provider manages needs its own permission on that Secret.</summary>
internal sealed class ManagedSecretTargets(
    IMongoCollection<Secret> secrets,
    AuthorizedNames authorizedNames,
    IActorContext actors
) : IStoredResourceTargets<BindSecret>
{
    public async Task<IReadOnlyList<ResourceTarget>> ResolveAsync(
        BindSecret operation,
        CancellationToken cancellationToken)
    {
        var secretId = authorizedNames.IdOf(operation, actors.Current)!;
        return await secrets.Find(SecretFilters.Identity(operation.TenantId, secretId) & SecretFilters.ProviderManaged)
            .AnyAsync(cancellationToken)
            ? [ResourceTarget.Of<Secret>(secretId, SecretsPermissions.ManagedBindingsWrite)]
            : [];
    }
}

internal sealed class BindSecretCommandHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    IMongoCollection<Secret> secrets,
    SecretBindingConsumerCatalog consumers,
    SecretBindingWrites writes,
    TimeProvider clock,
    SecretCommandTransaction transaction
) : IMediatorOutcomeHandler<BindSecret, SecretCommandOutcome>
{
    public async Task<SecretCommandOutcome> HandleAsync(BindSecret command, CancellationToken cancellationToken)
    {
        var accepted = Resolve(command, actors.Current);
        var consumerType = ResourceTypeId.Create(accepted.Consumer.ResourceTypeName);
        var binding = SecretBinding.Create(
                accepted.BindingId,
                consumerType.Value,
                accepted.Consumer.ResourceId,
                new AllSecretDeployments(),
                command.KeyMappings,
                command.Usage) with
            {
                Name = command.Name,
            };
        if (consumers.Find(consumerType) is null || !consumers.AcceptsBindingPurpose(binding))
            return new SecretCommandError(new SecretConsumerUnsupported(command.Consumer.Kind));

        return await transaction.ChangeAsync(
            new SecretCommandTarget(command.TenantId, command.Secret, accepted.SecretId, command.ExpectedVersions),
            (
                current, session,
                token) => BindAsync(current, binding, session, token),
            cancellationToken);
    }

    /// <summary>
    ///     The IDs that were authorized for the names: for a user by role, for Git by its accepted plan. No name is looked
    ///     up again, because it can belong to another resource by now.
    /// </summary>
    private AcceptedSecretBinding Resolve(BindSecret command, Actor actor) =>
        authorizedNames.IdOf(command, actor) is { } secretId &&
        authorizedNames.TargetOf(command, command.ConsumerTarget, actor) is { } consumer
            ? new AcceptedSecretBinding(ObjectId.GenerateNewId().ToString(), secretId, consumer)
            : command.Accepted ?? throw new InvalidOperationException(
                "An automation actor binds a Secret only with the IDs that it accepted.");

    private async Task<SecretCommandStep> BindAsync(
        Secret current,
        SecretBinding binding,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var added = current.AddBinding(binding, clock.GetUtcNow().UtcDateTime);
        if (added is not Secret bound)
            return added switch
            {
                SecretBindingSharingDenied error => new SecretCommandError(error),
                SecretBindingConsumerConflict error => new SecretCommandError(error),
                SecretBindingNameTaken error => new SecretCommandError(error),
                UnknownSecretBindingKeys error => new SecretCommandError(error),
                SecretBindingCapacityExceeded error => new SecretCommandError(error),
                Secret => throw new InvalidOperationException("The binding was added."),
            };
        // Another Secret of the tenant can have a binding with this name. The unique index decides between two commands
        // that both find it free: the later one repeats its transaction and is refused here.
        if (await secrets.Find(session, SecretFilters.DeclarationBindingName(current.TenantId, binding.Name))
                .AnyAsync(cancellationToken))
            return new SecretCommandError(new SecretBindingNameTaken(binding.Name));
        if (await writes.AdmitAsync(current, binding, session, cancellationToken) is not { } consumer)
            return new SecretCommandError(new SecretConsumerUnavailable());

        await writes.StoreAsync(bound, new SecretBindingAdded(binding.Id), session, cancellationToken);
        return new StoredSecretChange(bound, SecretAudit.BindingEntry(bound, binding, SecretAudit.Bound, consumer));
    }
}
