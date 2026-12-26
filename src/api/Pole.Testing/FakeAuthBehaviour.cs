// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Mediator;

namespace Pole.Testing;

/// <summary>
///     Skips authorization for isolated handler tests. Like the production pipeline, it gives a tenant operation a
///     resolved active tenant, here with the Owner role, so handlers can resolve the caller's read scope. A context
///     the test already set for the request's tenant is kept.
/// </summary>
public class FakeAuthBehaviour<TRequest, TResponse>(
    ITenantContextAccessor tenantContextAccessor,
    IServiceProvider services
) : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IMediatorRequest<TResponse>
    where TResponse : notnull
{
    public static readonly Dictionary<TRequest, MediatorResult<TResponse>> Mocks = new();

    public async Task<MediatorResult<TResponse>> Handle(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken)
    {
        if (Mocks.TryGetValue(request, out var response))
            return response;

        if (request is ITenantOperation { TenantId: { Length: > 0 } tenantId } &&
            tenantContextAccessor.Current?.TenantId != tenantId)
            tenantContextAccessor.Current = new TenantContext(
                tenantId,
                "Test tenant",
                TenantRole.Owner,
                ResourceGroupRoles.None);

        return await NamedTargetAuthorization.ResolveAsync(request, services, cancellationToken) is { } rejected
            ? rejected
            : await next();
    }
}
