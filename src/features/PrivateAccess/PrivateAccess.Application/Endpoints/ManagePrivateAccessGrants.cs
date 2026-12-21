// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Workloads;
using Pole.Features.PrivateAccess.Application.Grants;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Mediator;

namespace Pole.Features.PrivateAccess.Application.Endpoints;

/// <summary>Every grant of the tenant for its administrators, or the grants of one member.</summary>
[RequiresTenantPermission(PrivateAccessPermissions.GrantsManage)]
public sealed record ManagePrivateAccessGrantsRequest(
    [FromTenantHeader] string TenantId,
    [FromQuery] string? SubjectUserId
) : IMediatorRequest<ManagePrivateAccessGrantsOutcome>, ITenantOperation;

/// <summary>
///     A grant with the resource group it was issued in and the resource's current name, or null once the resource is
///     no longer registered.
/// </summary>
public sealed record ManagedPrivateAccessGrantDto(
    string Id,
    string TenantId,
    string SubjectUserId,
    string ResourceGroupId,
    string ResourceType,
    string ResourceId,
    string? ResourceName,
    string ResourceDeploymentId,
    string EndpointId,
    DateTime CreatedAtUtc,
    DateTime ExpiresAtUtc,
    bool Revoked
);

public sealed record ManagedPrivateAccessGrantList(
    IReadOnlyList<ManagedPrivateAccessGrantDto> Items
);

public union ManagePrivateAccessGrantsOutcome(ManagedPrivateAccessGrantList);

public sealed class ManagePrivateAccessGrantsHandler(
    LoadTenantPrivateAccessGrants loadGrants,
    LoadRegisteredResources loadResources
) : IMediatorOutcomeHandler<ManagePrivateAccessGrantsRequest, ManagePrivateAccessGrantsOutcome>
{
    public async Task<ManagePrivateAccessGrantsOutcome> HandleAsync(
        ManagePrivateAccessGrantsRequest request,
        CancellationToken cancellationToken = default)
    {
        var grants = await loadGrants(request.TenantId, request.SubjectUserId, cancellationToken);
        var resources = await loadResources(
            new LoadRegisteredResourcesRequest(
                request.TenantId,
                grants.Select(grant => new RegisteredResourceIdentity(
                        ResourceTypeId.Create(grant.ResourceType),
                        grant.ResourceId))
                    .Distinct()
                    .ToArray()),
            cancellationToken);
        var names = resources.ToDictionary(
            resource => (resource.ResourceTypeId.Value, resource.ResourceId),
            resource => resource.DisplayName);
        return new ManagedPrivateAccessGrantList(grants
            .Select(grant =>
            {
                var dto = grant.ToDto();
                return new ManagedPrivateAccessGrantDto(
                    dto.Id,
                    dto.TenantId,
                    dto.SubjectUserId,
                    grant.ResourceGroupId,
                    dto.ResourceType,
                    dto.ResourceId,
                    names.GetValueOrDefault((grant.ResourceType, grant.ResourceId)),
                    dto.ResourceDeploymentId,
                    dto.EndpointId,
                    dto.CreatedAtUtc,
                    dto.ExpiresAtUtc,
                    dto.Revoked);
            })
            .ToArray());
    }
}

public sealed class ManagePrivateAccessGrantsValidator : AbstractValidator<ManagePrivateAccessGrantsRequest>
{
    public ManagePrivateAccessGrantsValidator()
    {
        When(
            item => item.SubjectUserId is not null,
            () => RuleFor(item => item.SubjectUserId).NotEmpty().MaximumLength(120));
    }
}

public static class ManagePrivateAccessGrantsEndpoint
{
    public static IEndpointRouteBuilder MapManagePrivateAccessGrantsEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/manage",
                async (
                        IMediator mediator, [AsParameters] ManagePrivateAccessGrantsRequest request,
                        CancellationToken cancellationToken) =>
                    (await mediator.Send(request, cancellationToken)).ToHttpResult(outcome => outcome switch
                    {
                        ManagedPrivateAccessGrantList list => Results.Ok(list.Items),
                    }))
            .WithName("ManagePrivateAccessGrants")
            .Produces<IReadOnlyList<ManagedPrivateAccessGrantDto>>();
        return app;
    }
}
