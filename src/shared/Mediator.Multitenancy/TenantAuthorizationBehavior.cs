// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Claims;
using Pole.Actors;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;

namespace Pole.Mediator;

/// <summary>
///     Enforces each operation's access classification for the scope's actor. Tenant operations run only in the
///     caller's resolved active tenant and only with their declared permission; platform administration grants no
///     tenant access.
///     A resource-group permission is checked in the group of the operation's declared target instead of the
///     tenant role: an existing resource (not found when outside the read scope), also one whose type the request
///     names, a creation's group, any readable group for a list, or every group for a creation outside existing
///     groups. Additional targets of a multi-resource operation are then checked in their own groups.
///     An automation actor may only send resource commands that its authority covers; it has no tenant context,
///     permission or resource group. Any other kind of actor is refused.
/// </summary>
public sealed class TenantAuthorizationBehavior<TRequest, TResponse>(
    ITenantContextAccessor tenantContextAccessor,
    ITenantPermissionEvaluator permissions,
    TenantPermissionCatalog catalog,
    ResourceGroupAuthorizer resourceGroups,
    IActorContext actors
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

        if (actors.Current is AutomationActor automation)
            return AuthorizeAutomation(automation, request) is { } refused
                ? new PipelineRejected(refused)
                : await next();
        if (actors.Current is not (UserActor or AnonymousActor))
            return new PipelineRejected(new UserActorRequired());

        var rejection = kinds[0] switch
        {
            OperationAccessKind.Platform => AuthorizePlatform(),
            OperationAccessKind.Tenant => await AuthorizeTenantAsync((ITenantOperation)request, cancellationToken),
            _ => null,
        };
        return rejection is null ? await next() : new PipelineRejected(rejection);
    }

    private static IMediatorRejection? AuthorizeAutomation(AutomationActor actor, TRequest request)
    {
        if (request is not ITenantResourceCommand command)
            return new UserActorRequired();
        return command.TenantId is { } tenantId && actor.Covers(
            new ResourceCommandTarget(tenantId, command.ResourceKind, command.ResourceName, command.Effect))
            ? null
            : new AutomationCommandNotCovered();
    }

    private IMediatorRejection? AuthorizePlatform() =>
        actors.Current is UserActor { IsPlatformAdministrator: true } ? null : new TenantPlatformAdminRequired();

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

        // The membership belongs to a user; a scope that has one without the user was composed incorrectly.
        if (actors.Current is not UserActor)
            return new UserActorRequired();

        var permission = TenantPermissionDeclarations.Of(operation.GetType());
        if (permission is null)
            return new OperationAccessUndeclared(operation.GetType().Name);

        var declarations = ResourceGroupDeclarations.Of(operation.GetType());
        if (catalog.ScopeOf(permission) != TenantPermissionScope.ResourceGroup)
            return permissions.Has(permission) ? null : new TenantPermissionRequired(permission);

        // A resource-group operation without exactly one declared target never falls back to the tenant role: it
        // fails closed.
        if (declarations.Count != 1)
            return new OperationAccessUndeclared(operation.GetType().Name);

        // Kinds are public names, so an unknown one is rejected before any lookup and says nothing about resources.
        if (resourceGroups.UnknownKindsOf(operation) is { Count: > 0 } unknownKinds)
            return Unsupported(unknownKinds);

        // No tenant-level check: the target's group decides, so group-only memberships need nothing more here.
        var rejection = await AuthorizePrimaryAsync(operation, declarations[0], permission, cancellationToken);
        if (rejection is not null || !ResourceGroupDeclarations.DeclaresAdditionalTargets(operation.GetType()))
            return rejection;

        // Every other resource the operation involves is checked in its own group before the handler writes.
        foreach (var target in await resourceGroups.AdditionalTargetsAsync(operation, cancellationToken))
        {
            rejection = Rejection(await resourceGroups.AuthorizeTargetAsync(operation, target, cancellationToken));
            if (rejection is not null)
                return rejection;
        }

        return null;
    }

    private static IMediatorRejection? Rejection(ResourceTargetAccess access) => access switch
    {
        ResourceGroupAccessGranted => null,
        ResourceGroupResourceNotFound notFound => new TenantResourceNotFound(notFound.ResourceId, notFound.Problem),
        ResourceGroupPermissionRequired required => new TenantPermissionRequired(required.Permission),
        ResourceGroupTargetTypeUnknown unknown => Unsupported([unknown]),
    };

    private static RequestValidationRejected Unsupported(IEnumerable<ResourceGroupTargetTypeUnknown> types) => new(
        types
            .GroupBy(type => type.Field, StringComparer.Ordinal)
            .ToDictionary(
                field => field.Key,
                field => field.Select(type => $"Resource type '{type.ResourceTypeName}' is not supported.").ToArray(),
                StringComparer.Ordinal));

    private async Task<IMediatorRejection?> AuthorizePrimaryAsync(
        ITenantOperation operation,
        ResourceGroupDeclaration declaration,
        string permission,
        CancellationToken cancellationToken)
    {
        switch (declaration.Kind)
        {
            case ResourceGroupDeclarationKind.ReadScopedList:
                return resourceGroups.AuthorizeReadScopedList(permission)
                    ? null
                    : new TenantPermissionRequired(permission);
            case ResourceGroupDeclarationKind.AllResourceGroups:
                return resourceGroups.AuthorizeAllResourceGroups(permission)
                    ? null
                    : new TenantPermissionRequired(permission);
            case ResourceGroupDeclarationKind.NamedResource:
                return Rejection(
                    await resourceGroups.AuthorizeNamedResourceAsync(
                        (ITenantNamedResourceOperation)operation,
                        permission,
                        cancellationToken));
            case ResourceGroupDeclarationKind.ResourceByKind:
                return Rejection(
                    await resourceGroups.AuthorizeResourceByKindAsync(
                        (ITenantResourceByKindOperation)operation,
                        permission,
                        cancellationToken));
        }

        var access = declaration switch
        {
            { Kind: ResourceGroupDeclarationKind.Resource, ResourceType: { } resource } =>
                await resourceGroups.AuthorizeResourceAsync(
                    resource,
                    ResourceGroupDeclarations.ResourceIdOf(operation, resource),
                    permission,
                    cancellationToken),
            { Kind: ResourceGroupDeclarationKind.ResourceByName, ResourceType: { } resource } =>
                await resourceGroups.AuthorizeResourceByNameAsync(
                    (ITenantResourceByNameOperation)operation,
                    resource,
                    permission,
                    cancellationToken),
            { Kind: ResourceGroupDeclarationKind.ResourceGroupByName } =>
                await resourceGroups.AuthorizeResourceGroupByNameAsync(
                    (ITenantResourceGroupByNameTarget)operation,
                    permission,
                    cancellationToken),
            _ => resourceGroups.AuthorizeResourceGroup(
                ((ITenantResourceGroupTarget)operation).ResourceGroupId,
                permission),
        };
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
