// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Secrets.Application.Endpoints;
using Pole.Features.Secrets.Application.Mongo;
using Pole.Features.Secrets.Domain;

namespace Pole.Features.Secrets.Application.Bindings;

/// <summary>
///     A provider-managed credential, such as a PostgreSQL administrator Secret, may be bound to another consumer
///     only with <see cref="SecretsPermissions.ManagedBindingsWrite" /> in the Secret's group: that consumer could
///     read the credential through its workload. A Secret never becomes provider-managed after creation, so the
///     check cannot go stale before the binding is written.
/// </summary>
internal sealed class BindSecretTargets(
    IMongoCollection<Secret> secrets
) : IStoredResourceTargets<BindSecretRequest>
{
    public async Task<IReadOnlyList<ResourceTarget>> ResolveAsync(
        BindSecretRequest operation,
        CancellationToken cancellationToken)
    {
        var managed = await secrets
            .Find(SecretFilters.Identity(operation.TenantId, operation.Id) & SecretFilters.ProviderManaged)
            .AnyAsync(cancellationToken);
        return managed ? [ResourceTarget.Of<Secret>(operation.Id, SecretsPermissions.ManagedBindingsWrite)] : [];
    }
}

/// <summary>
///     Detaching a binding changes its consumer, so it requires that consumer's write permission in its group. The
///     route names only the binding; its consumer comes from the stored Secret. An unknown binding has no target,
///     and the handler reports it.
/// </summary>
internal sealed class DetachSecretBindingTargets(
    IMongoCollection<Secret> secrets
) : IStoredResourceTargets<DetachSecretBindingRequest>
{
    public async Task<IReadOnlyList<ResourceTarget>> ResolveAsync(
        DetachSecretBindingRequest operation,
        CancellationToken cancellationToken)
    {
        var secret = await secrets
            .Find(SecretFilters.Identity(operation.TenantId, operation.Id))
            .FirstOrDefaultAsync(cancellationToken);
        var bindingId = SecretIdentity.ObjectId(operation.BindingId);
        return secret?.Bindings.FirstOrDefault(binding => binding.Id == bindingId) is { } binding
            ?
            [
                ResourceTarget.Named(
                    binding.Consumer.ResourceType,
                    binding.Consumer.ResourceId,
                    ResourceAccess.Write,
                    nameof(DetachSecretBindingRequest.BindingId)),
            ]
            : [];
    }
}
