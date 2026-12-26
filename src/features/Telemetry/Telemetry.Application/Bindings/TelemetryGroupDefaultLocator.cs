// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Telemetry.Domain;

namespace Pole.Features.Telemetry.Application.Bindings;

/// <summary>
///     A group default is addressed by its group, also before it is set, so the group is what is located: a missing
///     or hidden group is a 404. A group that is being deleted is still found, so its default can be read and removed.
/// </summary>
internal sealed class TelemetryGroupDefaultLocator(
    GetResourceGroupOwnership getGroup
) : IResourceGroupLocator<TelemetryGroupDefault>
{
    public static ResourceNotFoundProblem GroupNotFound { get; } = new(
        "telemetry.resource-group-not-found",
        "Resource group not found",
        "resourceGroupId");

    public async Task<string?> LocateAsync(
        TenantReadScope scope,
        string resourceId,
        CancellationToken cancellationToken) => scope.Includes(resourceId) &&
        await ExistsAsync(scope.TenantId, resourceId, cancellationToken)
            ? resourceId
            : null;

    private async Task<bool> ExistsAsync(
        string tenantId,
        string resourceGroupId,
        CancellationToken ct) => await getGroup(tenantId, resourceGroupId, ct) switch
    {
        ResourceGroupOwnership => true,
        ResourceGroupOwnershipError error => error is ResourceGroupOwnershipDeleting,
    };
}
