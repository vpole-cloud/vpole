// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Telemetry.Application.Mongo;
using Pole.Features.Telemetry.Domain;

namespace Pole.Features.Telemetry.Application.Destinations;

internal sealed class TelemetryDestinationScopeGuard(
    IMongoCollection<TelemetryDestination> destinations
) : IIsolationScopeReferenceGuard
{
    public async Task<EnsureIsolationScopeUnreferencedOutcome> EnsureUnreferencedAsync(
        EnsureIsolationScopeUnreferencedRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default)
    {
        var filter = TelemetryDestinationFilters.InIsolationScope(
            request.TenantId,
            request.ResourceGroupId,
            request.IsolationScopeId);
        return await destinations.Find(session, filter).AnyAsync(cancellationToken)
            ? new IsolationScopeReferenced(request.IsolationScopeId)
            : new IsolationScopeUnreferenced();
    }
}
