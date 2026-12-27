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
///     The consumer of a stored binding, which a user must be allowed to change. A consumer that no longer exists (its
///     cleanup is asynchronous) needs no check, so its binding can still be removed: a binding never leaves the group of
///     its Secret, whose own write permission covers it. A stored type without a named locator is a server error, because
///     every registrable resource type registers one.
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
