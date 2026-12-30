// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Configuration;
using Pole.Mediator;
using DeleteWebServiceCommand = Pole.Features.WebServices.Application.Commands.DeleteWebService;
using Pole.Features.WebServices.Application.Commands;

namespace Pole.Features.WebServices.Application.Endpoints;

public static class DeleteWebServiceEndpoint
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapDeleteWebServiceEndpoint()
        {
            app.MapDelete(
                    "/{Name}",
                    async (
                            [FromServices] IMediator mediator, [AsParameters] DeleteWebServiceRequest request,
                            CancellationToken cancellationToken) =>
                        (await mediator.Send(request.ToCommand(), cancellationToken)).ToHttpResult(outcome =>
                            outcome switch
                            {
                                WebServiceSaved saved => Results.Accepted(
                                    value: new DeleteWebServiceResponse(saved.WebServiceId, saved.Placement)),
                                WebServiceCommandError error => WebServiceHttpMappings.MapCommandError(error),
                            }))
                .WithName("DeleteWebService")
                .WithDescription(
                    "Deletes a web service with its hostnames and connections. When it has connections, " +
                    "confirmedConnections must be the confirmation that GET /web-services/{name}/deletion returned; a " +
                    "missing or outdated one is a 409. With If-Match, only the version that a read returned as its ETag " +
                    "is deleted; otherwise the answer is 412.")
                .Sends<DeleteWebServiceCommand>()
                .WithAuditActions(WebServiceAudit.DeletionRequested)
                .Produces<DeleteWebServiceResponse>(StatusCodes.Status202Accepted);

            return app;
        }
    }
}

public sealed record DeleteWebServiceRequest(
    [FromRoute] string Name,
    [FromTenantHeader] string TenantId,
    [FromQuery(Name = "confirmedConnections")]
    string? ConfirmedConnections = null,
    [FromHeader(Name = ResourceETag.IfMatch)]
    string? IfMatch = null
)
{
    public DeleteWebServiceCommand ToCommand() => new(
        TenantId,
        Name,
        ResourceETag.ParseIfMatch(IfMatch),
        ConfirmedConnections);
}

/// <param name="Placement">Null when the deletion was repeated and the placement is already gone.</param>
public sealed record DeleteWebServiceResponse(
    string Id,
    PlacementSummaryDto? Placement
);
