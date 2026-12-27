// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Secrets.Application.Bindings;
using Pole.Features.Secrets.Application.Mongo;
using Pole.Features.Secrets.Domain;

namespace Pole.Features.Secrets.Application.Commands;

/// <summary>
///     Changes an existing binding, addressed by the names of its Secret and of itself. It changes what the consumer gets,
///     so a user needs write access to the consumer too, which only the stored binding tells.
/// </summary>
public interface INamedSecretBindingOperation : ITenantResourceByNameOperation<Secret>, ITenantStoredTargetsOperation
{
    string Binding { get; }

    /// <summary>
    ///     Whether the consumer can get more keys than before. For a credential that a provider manages this needs
    ///     <see cref="SecretsPermissions.ManagedBindingsWrite" />, like a new binding.
    /// </summary>
    bool GivesKeys { get; }
}

/// <summary>
///     The bindings that were authorized in this scope. The name is not looked up again after the check of the consumer:
///     another binding, for a consumer that the user may not change, can have it by now.
/// </summary>
internal sealed class AuthorizedSecretBindings(
    IActorContext actors
)
{
    private readonly Dictionary<INamedSecretBindingOperation, string?> _ids = new(ReferenceEqualityComparer.Instance);

    public void Record(INamedSecretBindingOperation operation, string? bindingId) => _ids[operation] = bindingId;

    /// <summary>
    ///     The binding that a user was authorized for, or <paramref name="acceptedId" /> of an automation actor. Null when
    ///     the Secret had no binding with that name.
    /// </summary>
    public string? IdOf(INamedSecretBindingOperation operation, string? acceptedId) =>
        _ids.TryGetValue(operation, out var id) ? id :
        actors.Current is AutomationActor && acceptedId is not null ? acceptedId :
        throw new InvalidOperationException("The binding was not authorized in this scope.");
}

internal abstract class NamedSecretBindingTargets<TOperation>(
    IMongoCollection<Secret> secrets,
    AuthorizedNames authorizedNames,
    IActorContext actors,
    AuthorizedSecretBindings bindings,
    SecretBindingConsumerTargets consumers
) : IStoredResourceTargets<TOperation>
    where TOperation : INamedSecretBindingOperation
{
    public async Task<IReadOnlyList<ResourceTarget>> ResolveAsync(
        TOperation operation,
        CancellationToken cancellationToken)
    {
        var secretId = authorizedNames.IdOf(operation, actors.Current)!;
        var secret = await secrets.Find(SecretFilters.Identity(operation.TenantId!, secretId))
            .FirstOrDefaultAsync(cancellationToken);
        var binding = secret?.Bindings.FirstOrDefault(item => item.Name == operation.Binding);
        bindings.Record(operation, binding?.Id);
        if (binding is null)
            return [];

        var consumer = await consumers.OfAsync(operation.TenantId!, binding.Consumer, cancellationToken);
        return operation.GivesKeys && secret!.Management is ProviderManagedSecret
            ? [ResourceTarget.Of<Secret>(secretId, SecretsPermissions.ManagedBindingsWrite), .. consumer]
            : consumer;
    }
}

internal sealed class ConfigureSecretBindingTargets(
    IMongoCollection<Secret> secrets,
    AuthorizedNames authorizedNames,
    IActorContext actors,
    AuthorizedSecretBindings bindings,
    SecretBindingConsumerTargets consumers
) : NamedSecretBindingTargets<ConfigureSecretBinding>(secrets, authorizedNames, actors, bindings, consumers);

internal sealed class RemoveSecretBindingTargets(
    IMongoCollection<Secret> secrets,
    AuthorizedNames authorizedNames,
    IActorContext actors,
    AuthorizedSecretBindings bindings,
    SecretBindingConsumerTargets consumers
) : NamedSecretBindingTargets<RemoveSecretBinding>(secrets, authorizedNames, actors, bindings, consumers);
