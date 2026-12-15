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
///     A resource-group permission is checked in the group of the operation's declared target instead of the
///     tenant role: an existing resource (not found when outside the read scope), a creation's group, or any
///     readable group for a list.
/// </summary>
public sealed class TenantAuthorizationBehavior<TRequest, TResponse>(
    ITenantContextAccessor tenantContextAccessor,
    ITenantPermissionEvaluator permissions,
    TenantPermissionCatalog catalog,
    ResourceGroupAuthorizer resourceGroups,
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
            return new PipelineRejected(new OperationAccessUndeclared(request.GetType().Name));

        var rejection = kinds[0] switch
        {
            OperationAccessKind.Platform => AuthorizePlatform(),
            OperationAccessKind.Tenant => await AuthorizeTenantAsync((ITenantOperation)request, cancellationToken),
            _ => null,
        };
        return rejection is null ? await next() : new PipelineRejected(rejection);
    }

    private IMediatorRejection? AuthorizePlatform()
    {
        var user = httpContextAccessor.HttpContext?.User;
        return user?.Identity?.IsAuthenticated == true &&
            user.Claims.Any(claim => claim.Type == Claims.Roles && claim.Value == Roles.Admin)
                ? null
                : new TenantPlatformAdminRequired();
    }

    private async Task<IMediatorRejection?> AuthorizeTenantAsync(
        ITenantOperation operation,
        CancellationToken cancellationToken)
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
        if (permission is null)
            return new OperationAccessUndeclared(operation.GetType().Name);

        var declarations = ResourceGroupDeclarations.Of(operation.GetType());
        if (catalog.ScopeOf(permission) != TenantPermissionScope.ResourceGroup)
            return permissions.Has(permission) ? null : new TenantPermissionRequired(permission);

        // Only a feature still listed as pending may fall back to the tenant role; any other undeclared
        // resource-group operation fails closed.
        if (declarations.Count == 0)
            return !OperationAccess.IsResourceGroupTargetPending(operation.GetType())
                ? new OperationAccessUndeclared(operation.GetType().Name)
                : permissions.Has(permission)
                    ? null
                    : new TenantPermissionRequired(permission);
        if (declarations.Count != 1)
            return new OperationAccessUndeclared(operation.GetType().Name);

        // No tenant-level check: the target's group decides, so group-only memberships need nothing more here.
        var declaration = declarations[0];
        if (declaration.Kind == ResourceGroupDeclarationKind.ReadScopedList)
            return resourceGroups.AuthorizeReadScopedList(permission) ? null : new TenantPermissionRequired(permission);

        var access = declaration is { Kind: ResourceGroupDeclarationKind.Resource, ResourceType: { } resource }
            ? await resourceGroups.AuthorizeResourceAsync(
                resource,
                ResourceGroupDeclarations.ResourceIdOf(operation, resource),
                permission,
                cancellationToken)
            : resourceGroups.AuthorizeResourceGroup(
                ((ITenantResourceGroupTarget)operation).ResourceGroupId,
                permission);
        return access switch
        {
            ResourceGroupAccessGranted => null,
            ResourceGroupResourceNotFound notFound => new TenantResourceNotFound(notFound.ResourceId, notFound.Problem),
            ResourceGroupPermissionRequired required => new TenantPermissionRequired(required.Permission),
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
