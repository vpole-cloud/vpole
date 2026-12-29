// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Common;
using Pole.Mediator;

namespace Pole.Features.Functions.Application.Endpoints;

public static class DeleteFunctionAppEndpoint
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapDeleteFunctionAppEndpoint()
        {
            app.MapDelete(
                    "/{Name}",
                    async (
                            [FromServices] IMediator mediator, [AsParameters] DeleteFunctionAppRequest request,
                            CancellationToken cancellationToken) =>
                        (await mediator.Send(request.ToCommand(), cancellationToken)).ToHttpResult(outcome =>
                            outcome switch
                            {
                                FunctionAppSaved saved => Results.Accepted(
                                    value: new DeleteFunctionAppResponse(saved.FunctionAppId)),
                                FunctionCommandError error => FunctionAppHttpMappings.MapCommandError(error),
                            }))
                .WithName("DeleteFunctionApp")
                .WithDescription(
                    "Deletes a Function App with its revisions, runs and connections. When it has connections, " +
                    "confirmedConnections must be the confirmation that GET /function-apps/{name}/deletion returned; a " +
                    "missing or outdated one is a 409. With If-Match, only the version that a read returned as its ETag " +
                    "is deleted; otherwise the answer is 412.")
                .Sends<DeleteFunctionApp>()
                .WithAuditActions(FunctionAudit.DeletionRequested)
                .Produces<DeleteFunctionAppResponse>(StatusCodes.Status202Accepted);

            return app;
        }
    }
}

public sealed record DeleteFunctionAppRequest(
    [FromRoute] string Name,
    [FromTenantHeader] string TenantId,
    [FromQuery(Name = "confirmedConnections")]
    string? ConfirmedConnections = null,
    [FromHeader(Name = ResourceETag.IfMatch)]
    string? IfMatch = null
)
{
    public DeleteFunctionApp ToCommand() => new(
        TenantId,
        Name,
        ResourceETag.ParseIfMatch(IfMatch),
        ConfirmedConnections);
}

public sealed record DeleteFunctionAppResponse(
    string FunctionAppId
);
