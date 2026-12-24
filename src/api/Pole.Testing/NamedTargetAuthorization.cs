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
        if (request is not (ITenantResourceByNameOperation or ITenantResourceGroupByNameTarget) ||
            services.GetRequiredService<IActorContext>().Current is AutomationActor)
            return null;

        var authorizer = services.GetRequiredService<ResourceGroupAuthorizer>();
        var permission = TenantPermissionDeclarations.Of(request.GetType()) ?? throw new InvalidOperationException(
            $"Operation '{request.GetType().FullName}' declares no permission.");
        var access = request is ITenantResourceGroupByNameTarget group
            ? await authorizer.AuthorizeResourceGroupByNameAsync(group, permission, cancellationToken)
            : await authorizer.AuthorizeResourceByNameAsync(
                (ITenantResourceByNameOperation)request,
                ResourceGroupDeclarations.Of(request.GetType()).Single().ResourceType!,
                permission,
                cancellationToken);
        return access switch
        {
            ResourceGroupAccessGranted => null,
            ResourceGroupResourceNotFound missing => new PipelineRejected(
                new TenantResourceNotFound(missing.ResourceId, missing.Problem)),
            ResourceGroupPermissionRequired required => new PipelineRejected(
                new TenantPermissionRequired(required.Permission)),
        };
    }
}
