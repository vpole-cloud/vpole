// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Common;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Mediator;

namespace Pole.Features.Functions.Application.Endpoints;

public static class CreateFunctionAppEndpoint
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapCreateFunctionAppEndpoint()
        {
            app.MapPost(
                    "/",
                    async (
                            [FromServices] IMediator mediator, [AsParameters] CreateFunctionAppRequest request,
                            CancellationToken cancellationToken) =>
                        (await mediator.Send(request.ToCommand(), cancellationToken)).ToHttpResult(outcome =>
                            outcome switch
                            {
                                FunctionAppSaved saved => Results.Accepted(
                                    value: new CreateFunctionAppResponse(
                                        saved.FunctionAppId,
                                        saved.RevisionId!,
                                        saved.RevisionNumber,
                                        saved.Placement!)),
                                FunctionCommandError error => FunctionAppHttpMappings.MapCommandError(error),
                            }))
                .WithName("CreateFunctionApp")
                .Sends<CreateFunctionApp>()
                .WithAuditActions(FunctionAudit.Created)
                .Produces<CreateFunctionAppResponse>(StatusCodes.Status202Accepted);

            return app;
        }
    }
}

public sealed record CreateFunctionAppRequest(
    [FromBody] CreateFunctionAppRequestBody Body,
    [FromTenantHeader] string TenantId
)
{
    public CreateFunctionApp ToCommand() => new(
        TenantId,
        Body.Name,
        Body.FunctionRoute,
        Body.ResourceGroup,
        Body.Spec,
        Body.Tags,
        Body.Placement);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateFunctionAppRequestBody(
    string Name,
    string FunctionRoute,
    string ResourceGroup,
    FunctionAppSpec Spec,
    ImmutableHashSet<string> Tags,
    FunctionAppPlacementSpec? Placement = null
);

public sealed record CreateFunctionAppResponse(
    string FunctionAppId,
    string RevisionId,
    int RevisionNumber,
    PlacementSummaryDto Placement
);
