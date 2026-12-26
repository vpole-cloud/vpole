// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Mediator;
using Pole.Testing;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>
///     Skips authorization for Mediator-level tests. Like the production pipeline, it gives a tenant operation a
///     resolved active tenant, here with the Owner role, so handlers can resolve the caller's read scope. A context
///     the test already set is kept; one for a different tenant than the request fails the test.
/// </summary>
public class FakeAuthBehaviour<TRequest, TResponse>(
    ITenantContextAccessor tenantContextAccessor,
    IServiceProvider services
) : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IMediatorRequest<TResponse>
    where TResponse : notnull
{
    public async Task<MediatorResult<TResponse>> Handle(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken)
    {
        if (request is ITenantOperation { TenantId: { Length: > 0 } tenantId })
        {
            if (tenantContextAccessor.Current is null)
                tenantContextAccessor.Current = new TenantContext(
                    tenantId,
                    "Test tenant",
                    TenantRole.Owner,
                    ResourceGroupRoles.None);
            else if (tenantContextAccessor.Current.TenantId != tenantId)
                throw new InvalidOperationException(
                    $"Test setup error: {typeof(TRequest).Name} targets tenant '{tenantId}', but this scope's " +
                    $"active tenant is '{tenantContextAccessor.Current.TenantId}'. Send it from a new service scope.");
        }

        return await NamedTargetAuthorization.ResolveAsync(request, services, cancellationToken) is { } rejected
            ? rejected
            : await next();
    }
}
