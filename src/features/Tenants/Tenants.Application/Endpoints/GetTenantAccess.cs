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
using Pole.Features.Tenants.Application.Members;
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
///     The permissions the caller's membership grants. <see cref="Tenant" /> holds the permissions checked without a
///     group: Tenant-scoped ones, and those any member has. <see cref="ResourceGroups" /> holds ResourceGroup-scoped
///     ones. A null <see cref="Role" /> is a member of selected resource groups only.
/// </summary>
public sealed record TenantAccessDto(
    string TenantId,
    TenantRole? Role,
    IReadOnlyList<string> Tenant,
    TenantResourceGroupAccessDto ResourceGroups
);

/// <summary>
///     <see cref="All" /> applies in every resource group; <see cref="Groups" /> adds the permissions that a role in
///     one group grants there beyond <see cref="All" />.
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
    TenantPermissionCatalog catalog,
    TenantPermissionEvaluatorFactory evaluators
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

        // The evaluator is what TenantAuthorizationBehavior uses, so the answer cannot drift from enforcement.
        var context = member.ToContext(tenant!);
        var evaluator = evaluators.For(context);
        var all = Granted(permission => permission.Scope == TenantPermissionScope.ResourceGroup &&
            evaluator.ReadScopeFor(permission.Id).Groups is AllResourceGroups);
        var groups = context.ResourceGroupRoles
            .ByGroup
            .Keys
            .Order(StringComparer.Ordinal)
            .Select(group => (Group: group,
                Permissions: Granted(permission =>
                    evaluator.Has(permission.Id, group) && !all.Contains(permission.Id, StringComparer.Ordinal))))
            .Where(entry => entry.Permissions.Count > 0)
            .ToDictionary(entry => entry.Group, entry => entry.Permissions, StringComparer.Ordinal);
        return new TenantAccessDto(
            request.TenantId,
            member.Role,
            Granted(permission =>
                permission.Scope != TenantPermissionScope.ResourceGroup && evaluator.Has(permission.Id)),
            new TenantResourceGroupAccessDto(all, groups));
    }

    private IReadOnlyList<string> Granted(Func<TenantPermission, bool> granted) => catalog.Permissions
        .Where(granted)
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
