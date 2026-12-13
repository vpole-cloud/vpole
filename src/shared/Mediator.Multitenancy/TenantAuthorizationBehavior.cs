// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;

namespace Pole.Mediator;

/// <summary>
///     Enforces each operation's access classification. Tenant operations run only in the caller's resolved
///     active tenant and only with their declared permission; platform administration grants no tenant access.
/// </summary>
public sealed class TenantAuthorizationBehavior<TRequest, TResponse>(
    ITenantContextAccessor tenantContextAccessor,
    ITenantPermissionEvaluator permissions,
    IHttpContextAccessor httpContextAccessor
) : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IMediatorRequest<TResponse>
    where TResponse : notnull
{
    public async Task<MediatorResult<TResponse>> Handle(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken)
    {
        var kinds = OperationAccess.Of(request.GetType());
        if (kinds.Count != 1)
            return kinds.Count == 0 && AllowUnclassifiedDuringMigration
                ? await next()
                : new PipelineRejected(new OperationAccessUndeclared(request.GetType().Name));

        var rejection = kinds[0] switch
        {
            OperationAccessKind.Platform => AuthorizePlatform(),
            OperationAccessKind.Tenant => AuthorizeTenant((ITenantOperation)request),
            _ => null,
        };
        return rejection is null ? await next() : new PipelineRejected(rejection);
    }

    // TODO(#133): remove when every operation is classified.
    private const bool AllowUnclassifiedDuringMigration = true;

    private IMediatorRejection? AuthorizePlatform()
    {
        var user = httpContextAccessor.HttpContext?.User;
        return user?.Identity?.IsAuthenticated == true &&
            user.Claims.Any(claim => claim.Type == Claims.Roles && claim.Value == Roles.Admin)
                ? null
                : new TenantPlatformAdminRequired();
    }

    private IMediatorRejection? AuthorizeTenant(ITenantOperation operation)
    {
        if (string.IsNullOrWhiteSpace(operation.TenantId))
            return new RequestValidationRejected(
                new Dictionary<string, string[]>
                {
                    [TenantHeaders.TenantId] =
                    [
                        $"{TenantHeaders.TenantId} is required for tenant-scoped operations.",
                    ],
                });

        var tenantContext = tenantContextAccessor.Current;
        if (tenantContext is null)
            return new TenantContextRequired();

        if (!string.Equals(operation.TenantId, tenantContext.TenantId, StringComparison.Ordinal))
            return new TenantContextMismatch();

        var permission = TenantPermissionDeclarations.Of(operation.GetType());
        if (permission is not null)
            return permissions.Has(permission) ? null : new TenantPermissionRequired(permission);

        // TODO(#133): transitional markers; an operation without a permission is rejected afterwards.
        return operation switch
        {
            ITenantWriteOperation when !tenantContext.Role.CanWrite() => new TenantRoleRequired(TenantRole.Member),
            ITenantReadOperation when !tenantContext.Role.CanRead() => new TenantRoleRequired(TenantRole.Viewer),
            ITenantReadOperation or ITenantWriteOperation => null,
            _ => new OperationAccessUndeclared(operation.GetType().Name),
        };
    }
}

public static class ClaimPrincipalExtensions
{
    extension(ClaimsPrincipal claimsPrincipal)
    {
        public IEnumerable<string> Roles =>
            claimsPrincipal.Claims.Where(c => c.Type == Claims.Roles).Select(c => c.Value);
    }
}
