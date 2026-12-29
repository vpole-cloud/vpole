// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Telemetry.Application.Common;
using Pole.Features.Telemetry.Application.Exporter;
using Pole.Features.Telemetry.Domain;

namespace Pole.Features.Telemetry.Application.Destinations;

/// <summary>Destinations that the caller may see, with their delivery, users and Git source.</summary>
public sealed class TelemetryDestinationViews(
    TelemetryDestinationUsers users,
    TelemetryDeliveryReads deliveries,
    IGitOpsMutations git,
    ITenantPermissionEvaluator permissions
)
{
    /// <summary>The number of queries does not depend on the number of destinations.</summary>
    public async Task<IReadOnlyList<TelemetryDestinationDto>> LoadAsync(
        string tenantId,
        IReadOnlyCollection<TelemetryDestination> destinations,
        CancellationToken ct)
    {
        var ids = destinations.Select(destination => destination.Id).ToArray();
        var usedBy = await users.LoadAsync(tenantId, ids, ct);
        var states = await deliveries.LoadAsync(tenantId, ids, usedBy, ct);
        var gitOps = await git.StatusesAsync(
            new LoadGitResourceStatusesRequest(tenantId, TelemetryDeclarationKinds.Destination, ids),
            ct);
        var scope = permissions.ReadScopeFor(TelemetryPermissions.BindingsRead);
        return
        [
            .. destinations.Select(destination => TelemetryDestinationDto.From(
                destination,
                gitOps.GetValueOrDefault(destination.Id),
                states[destination.Id],
                TelemetryDestinationUsageDto.From(usedBy[destination.Id], scope))),
        ];
    }
}
