// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Mediator;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>
///     Skips authorization for Mediator-level tests. Like the production pipeline, it gives a tenant operation a
///     resolved active tenant, here with the Owner role, so handlers can resolve the caller's read scope.
/// </summary>
public class FakeAuthBehaviour<TRequest, TResponse>(
    ITenantContextAccessor tenantContextAccessor
) : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IMediatorRequest<TResponse>
    where TResponse : notnull
{
    public Task<MediatorResult<TResponse>> Handle(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken)
    {
        if (request is ITenantOperation { TenantId: { Length: > 0 } tenantId } &&
            tenantContextAccessor.Current?.TenantId != tenantId)
            tenantContextAccessor.Current = new TenantContext(tenantId, "Test tenant", TenantRole.Owner);

        return next();
    }
}
