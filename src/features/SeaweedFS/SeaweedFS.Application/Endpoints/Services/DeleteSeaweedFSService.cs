// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Mediator;
using Pole.Validation;

namespace Pole.Features.SeaweedFS.Application.Endpoints.Services;

public union DeleteSeaweedFSServiceOutcome(
    SeaweedFSServiceDto,
    SeaweedFSNotFound,
    SeaweedFSConflict);

[RequiresTenantPermission(SeaweedFSPermissions.Delete)]
public sealed record DeleteSeaweedFSServiceRequest(
    [FromRoute] string Id,
    [FromQuery] long ExpectedRevision,
    [FromTenantHeader] string TenantId,
    CurrentUser User
) : IMediatorRequest<DeleteSeaweedFSServiceOutcome>, ITenantResourceByIdOperation<SeaweedFSService>;

public sealed class DeleteSeaweedFSServiceValidator : AbstractValidator<DeleteSeaweedFSServiceRequest>
{
    public DeleteSeaweedFSServiceValidator()
    {
        RuleFor(x => x.Id).MongoObjectId("SeaweedFS ID");
        RuleFor(x => x.ExpectedRevision).GreaterThan(0);
    }
}

public sealed class DeleteSeaweedFSServiceHandler(
    SeaweedFSServiceMutations mutations
) : IMediatorOutcomeHandler<DeleteSeaweedFSServiceRequest, DeleteSeaweedFSServiceOutcome>
{
    public async Task<DeleteSeaweedFSServiceOutcome> HandleAsync(
        DeleteSeaweedFSServiceRequest request,
        CancellationToken cancellationToken = default)
    {
        var result = await mutations.DeleteAsync(
            request.TenantId,
            request.Id,
            request.ExpectedRevision,
            SeaweedFSAudit.User(request.User),
            cancellationToken);
        return result switch
        {
            SeaweedFSServiceDto value => value,
            SeaweedFSNotFound value => value,
            SeaweedFSConflict value => value,
        };
    }
}

public static class DeleteSeaweedFSServiceEndpoint
{
    public static IEndpointRouteBuilder MapDeleteSeaweedFSServiceEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapDelete(
                "/{Id}",
                async (
                    IMediator mediator, [AsParameters] DeleteSeaweedFSServiceRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    SeaweedFSServiceDto value => Results.Ok(value),
                    SeaweedFSNotFound => SeaweedFSHttpMappings.Problem(
                        404,
                        "not-found",
                        "SeaweedFS resource not found"),
                    SeaweedFSConflict error => SeaweedFSHttpMappings.Problem(
                        409,
                        error.Code,
                        "SeaweedFS resource changed or operation unavailable")
                }))
            .WithName("DeleteSeaweedFSService")
            .WithAuditActions(SeaweedFSAudit.DeletionRequested)
            .Produces<SeaweedFSServiceDto>();
        return app;
    }
}
