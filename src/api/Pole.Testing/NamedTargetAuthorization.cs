// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Mediator;

namespace Pole.Testing;

/// <summary>
///     Tests that skip authorization still resolve the names an operation declares: its handler needs the ID that
///     production authorization records, and a missing name never reaches a handler.
/// </summary>
public static class NamedTargetAuthorization
{
    public static async Task<PipelineRejected?> ResolveAsync(
        object request,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        if (request is not (ITenantResourceByNameOperation or ITenantResourceGroupByNameTarget
                or ITenantResourceByKindOperation) ||
            services.GetRequiredService<IActorContext>().Current is AutomationActor)
            return null;

        var authorizer = services.GetRequiredService<ResourceGroupAuthorizer>();
        var permission = TenantPermissionDeclarations.Of(request.GetType()) ?? throw new InvalidOperationException(
            $"Operation '{request.GetType().FullName}' declares no permission.");
        if (request is ITenantResourceByKindOperation byKind)
            return await ResolveKindsAsync(byKind, authorizer, permission, cancellationToken);

        var access = request is ITenantResourceGroupByNameTarget group
            ? await authorizer.AuthorizeResourceGroupByNameAsync(group, permission, cancellationToken)
            : await authorizer.AuthorizeResourceByNameAsync(
                (ITenantResourceByNameOperation)request,
                ResourceGroupDeclarations.Of(request.GetType()).Single().ResourceType!,
                permission,
                cancellationToken);
        return access switch
        {
            ResourceGroupAccessGranted => await ResolveNamedTargetsAsync(
                (ITenantOperation)request,
                authorizer,
                cancellationToken),
            ResourceGroupResourceNotFound missing => new PipelineRejected(
                new TenantResourceNotFound(missing.ResourceId, missing.Problem)),
            ResourceGroupPermissionRequired required => new PipelineRejected(
                new TenantPermissionRequired(required.Permission)),
        };
    }

    /// <summary>
    ///     The other resources of the operation: the resolvers of stored targets run as in production, because a handler
    ///     relies on what they record. Only a target given by name is looked up; the permission checks stay skipped.
    /// </summary>
    private static async Task<PipelineRejected?> ResolveNamedTargetsAsync(
        ITenantOperation operation,
        ResourceGroupAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        var targets = await authorizer.AdditionalTargetsAsync(operation, cancellationToken);
        foreach (var target in targets.Where(item => item.ResourceName is not null))
            if (Rejection(await authorizer.AuthorizeTargetAsync(operation, target, cancellationToken)) is { } refused)
                return refused;
        return null;
    }

    private static async Task<PipelineRejected?> ResolveKindsAsync(
        ITenantResourceByKindOperation operation,
        ResourceGroupAuthorizer authorizer,
        string permission,
        CancellationToken cancellationToken)
    {
        if (Rejection(await authorizer.AuthorizeResourceByKindAsync(operation, permission, cancellationToken)) is
            { } rejected)
            return rejected;
        foreach (var target in await authorizer.AdditionalTargetsAsync(operation, cancellationToken))
            if (Rejection(await authorizer.AuthorizeTargetAsync(operation, target, cancellationToken)) is { } refused)
                return refused;
        return null;
    }

    private static PipelineRejected? Rejection(ResourceTargetAccess access) => access switch
    {
        ResourceGroupAccessGranted => null,
        ResourceGroupResourceNotFound missing => new PipelineRejected(
            new TenantResourceNotFound(missing.ResourceId, missing.Problem)),
        ResourceGroupPermissionRequired required => new PipelineRejected(
            new TenantPermissionRequired(required.Permission)),
        ResourceGroupTargetTypeUnknown unknown => throw new InvalidOperationException(
            $"Test setup error: no resource kind '{unknown.ResourceTypeName}' is registered for '{unknown.Field}'."),
    };
}
