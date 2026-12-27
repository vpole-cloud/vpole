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
///     and the handler reports it. A consumer that no longer exists (its cleanup is asynchronous) is not a target
///     either: bindings are admitted only within the Secret's group and groups never change, so the Secret's own
///     write permission, already checked, covers the stale binding. A stored consumer type without a named locator
///     is a server error, never a validation problem: every registrable resource type registers one.
/// </summary>
internal sealed class DetachSecretBindingTargets(
    IMongoCollection<Secret> secrets,
    SecretBindingConsumerTargets consumers
) : IStoredResourceTargets<DetachSecretBindingRequest>
{
    public async Task<IReadOnlyList<ResourceTarget>> ResolveAsync(
        DetachSecretBindingRequest operation,
        CancellationToken cancellationToken)
    {
        var secret = await secrets.Find(SecretFilters.Identity(operation.TenantId, operation.Id))
            .FirstOrDefaultAsync(cancellationToken);
        var bindingId = SecretIdentity.ObjectId(operation.BindingId);
        return secret?.Bindings.FirstOrDefault(binding => binding.Id == bindingId) is { } binding
            ? await consumers.OfAsync(operation.TenantId, binding.Consumer, cancellationToken)
            : [];
    }
}

/// <summary>
///     The consumer of a stored binding, which a user must be allowed to change. A consumer that no longer exists needs no
///     check, so its binding can still be removed.
/// </summary>
internal sealed class SecretBindingConsumerTargets(
    ResourceGroupLocators locators,
    IServiceProvider services
)
{
    public async Task<IReadOnlyList<ResourceTarget>> OfAsync(
        string tenantId,
        SecretConsumerIdentity consumer,
        CancellationToken cancellationToken)
    {
        var locator = locators.FindNamed(consumer.ResourceType) ?? throw new InvalidOperationException(
            $"Secret binding consumer type '{consumer.ResourceType}' has no named resource-group locator.");
        return await locator.Locate(
            services,
            TenantReadScope.AllGroups(tenantId),
            consumer.ResourceId,
            cancellationToken) is null
            ? []
            : [ResourceTarget.KnownNamed(consumer.ResourceType, consumer.ResourceId, ResourceAccess.Write)];
    }
}
