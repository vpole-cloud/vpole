// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Tenants.Application.Common;
using Pole.Features.Tenants.Application.Members;
using Pole.Features.Tenants.Domain;
using Pole.Mediator;
using static Pole.Features.Tenants.Application.TenantMemberAuthorizationHttpProblemMappings;

namespace Pole.Features.Tenants.Application.Endpoints.Members;

public sealed record UpdateTenantMemberRequest(
    [FromRoute] string TenantId,
    [FromRoute] string MemberId,
    [FromBody] UpdateTenantMemberRequestBody Body,
    CurrentUser User
) : IMediatorRequest<UpdateTenantMemberOutcome>, ITenantMemberRoleOperation, ITenantMemberTargetOperation
{
    public TenantRole? Role => Body.Role;
}

/// <summary>Replaces every role of the member.</summary>
public sealed record UpdateTenantMemberRequestBody(
    [property: JsonRequired] TenantRole? Role,
    [property: JsonRequired] IReadOnlyList<TenantMemberGroupRoleDto> ResourceGroupRoles,
    long ExpectedRevision
) : IAssignedRoles;

public union UpdateTenantMemberOutcome(
    TenantMemberDto,
    TenantNotFound,
    TenantMemberNotFound,
    TenantLastOwner,
    TenantMemberManagementForbidden,
    TenantMemberRevisionConflict,
    ResourceGroupsUnavailable);

public sealed class UpdateTenantMemberValidator : AbstractValidator<UpdateTenantMemberRequest>
{
    public UpdateTenantMemberValidator()
    {
        RuleFor(request => request.TenantId).RouteObjectId();
        RuleFor(request => request.MemberId).RouteObjectId();
        RuleFor(request => request.Body).AssignedRoles();
        RuleFor(request => request.Body.ExpectedRevision).GreaterThan(0);
    }
}

public sealed class UpdateTenantMemberHandler(
    PersistUpdatedTenantMemberRoles persistUpdatedTenantMemberRoles
) : IMediatorOutcomeHandler<UpdateTenantMemberRequest, UpdateTenantMemberOutcome>
{
    public async Task<UpdateTenantMemberOutcome> HandleAsync(
        UpdateTenantMemberRequest request,
        CancellationToken cancellationToken = default)
    {
        var persisted = await persistUpdatedTenantMemberRoles(
            new UpdateTenantMemberRoles(
                request.TenantId,
                request.MemberId,
                request.Body.ToAssignment(),
                request.Body.ExpectedRevision,
                new TenantMemberActor(request.User.UserId),
                TenantAccessAudit.User(request.User)),
            cancellationToken);
        return persisted switch
        {
            TenantMember updated => updated.ToDto(),
            TenantNotFound error => error,
            TenantMemberNotFound error => error,
            TenantLastOwner error => error,
            TenantMemberManagementForbidden error => error,
            TenantMemberRevisionConflict error => error,
            ResourceGroupsUnavailable error => error,
        };
    }
}

public static class UpdateTenantMemberEndpoint
{
    public static IEndpointRouteBuilder MapUpdateTenantMemberEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPut(
                "/{TenantId}/members/{MemberId}",
                async (
                    IMediator mediator, [AsParameters] UpdateTenantMemberRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        TenantMemberDto member => Results.Ok(member),
                        TenantNotFound error => MapTenantNotFound(error),
                        TenantMemberNotFound error => MapMemberNotFound(error),
                        TenantLastOwner error => MapLastOwner(error),
                        TenantMemberManagementForbidden error => MapMemberManagementForbidden(error),
                        TenantMemberRevisionConflict error => MapMemberRevisionConflict(error),
                        ResourceGroupsUnavailable error => MapResourceGroupsUnavailable(error),
                    });
                })
            .WithName("UpdateTenantMember")
            .WithAuditActions(TenantAccessAudit.MemberRoleChanged)
            .Produces<TenantMemberDto>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
        return app;
    }
}
