// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Tenants.Application.Common;
using Pole.Features.Tenants.Application.Tenants;
using Pole.Mediator;
using static Pole.Features.Tenants.Application.TenantMemberAuthorizationHttpProblemMappings;

namespace Pole.Features.Tenants.Application.Endpoints;

/// <summary>
///     The caller reads their own effective permissions in the route tenant. It is self-service: the answer
///     describes only the caller's live membership, so any member may read it and nobody else learns anything.
/// </summary>
public sealed record GetTenantAccessRequest(
    [FromRoute] string TenantId,
    [FromClaim(Claims.UserId)] ClaimValue CurrentUserId
) : IMediatorRequest<GetTenantAccessOutcome>, ISelfServiceOperation;

/// <summary>
///     The permissions the caller's membership grants. <see cref="Tenant" /> holds Tenant-scoped permissions;
///     <see cref="ResourceGroups" /> holds ResourceGroup-scoped ones.
/// </summary>
public sealed record TenantAccessDto(
    string TenantId,
    TenantRole Role,
    IReadOnlyList<string> Tenant,
    TenantResourceGroupAccessDto ResourceGroups
);

/// <summary>
///     <see cref="All" /> applies in every resource group; <see cref="Groups" /> adds permissions granted in one
///     group. Every role is currently tenant-wide, so <see cref="Groups" /> is empty.
/// </summary>
public sealed record TenantResourceGroupAccessDto(
    IReadOnlyList<string> All,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Groups
);

// An unknown tenant and a tenant without the caller are the same answer, so the route reveals nothing.
public union GetTenantAccessOutcome(TenantAccessDto, TenantMembershipRequired);

public sealed class GetTenantAccessValidator : AbstractValidator<GetTenantAccessRequest>
{
    public GetTenantAccessValidator() => RuleFor(request => request.TenantId).RouteObjectId();
}

public sealed class GetTenantAccessHandler(
    LoadTenant loadTenant,
    TenantPermissionCatalog catalog
) : IMediatorOutcomeHandler<GetTenantAccessRequest, GetTenantAccessOutcome>
{
    public async Task<GetTenantAccessOutcome> HandleAsync(
        GetTenantAccessRequest request,
        CancellationToken cancellationToken = default)
    {
        var tenant = await loadTenant(request.TenantId, cancellationToken);
        var member = tenant?.Members.FirstOrDefault(item => item.UserId == request.CurrentUserId.Value);
        if (member is null)
            return new TenantMembershipRequired(request.TenantId);

        return new TenantAccessDto(
            request.TenantId,
            member.Role,
            Granted(member.Role, TenantPermissionScope.Tenant),
            new TenantResourceGroupAccessDto(
                Granted(member.Role, TenantPermissionScope.ResourceGroup),
                new Dictionary<string, IReadOnlyList<string>>()));
    }

    // The catalog is what TenantAuthorizationBehavior evaluates, so the answer cannot drift from enforcement.
    private string[] Granted(TenantRole role, TenantPermissionScope scope) => catalog.Permissions
        .Where(permission => permission.Scope == scope && catalog.Grants(role, permission.Id))
        .Select(permission => permission.Id)
        .Order(StringComparer.Ordinal)
        .ToArray();
}

public static class GetTenantAccessEndpoint
{
    public static IEndpointRouteBuilder MapGetTenantAccessEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/{TenantId}/access",
                async (
                    IMediator mediator, [AsParameters] GetTenantAccessRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        TenantAccessDto access => Results.Ok(access),
                        TenantMembershipRequired error => MapMembershipRequired(error),
                    });
                })
            .WithName("GetTenantAccess")
            .Produces<TenantAccessDto>()
            .ProducesProblem(StatusCodes.Status403Forbidden);
        return app;
    }
}
