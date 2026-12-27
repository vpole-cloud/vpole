// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.Secrets.Domain;

namespace Pole.Features.Secrets.Application.Bindings;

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
