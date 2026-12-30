// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Common;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Mediator;

namespace Pole.Features.Functions.Application.Endpoints;

public static class UpdateFunctionApp
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapUpdateFunctionAppEndpoint()
        {
            app.MapPut(
                    "/{Name}",
                    async (
                            [FromServices] IMediator mediator, [AsParameters] UpdateFunctionAppRequest request,
                            CancellationToken cancellationToken) =>
                        (await mediator.Send(request.ToCommand(), cancellationToken)).ToHttpResult(outcome =>
                            outcome switch
                            {
                                FunctionAppSaved saved => Results.Accepted(
                                    value: new UpdateFunctionAppResponse(
                                        saved.FunctionAppId,
                                        saved.RevisionId!,
                                        saved.RevisionNumber,
                                        saved.Placement!)),
                                FunctionCommandError error => FunctionAppHttpMappings.MapCommandError(error),
                            }))
                .WithName("UpdateFunctionApp")
                .WithDescription(
                    "Replaces what a Function App runs, by its name; the change becomes a new revision. Values that the " +
                    "app runs already change nothing, and the answer has its current revision. With If-Match, " +
                    "only the version that a read returned as its ETag is changed; otherwise the answer is 412.")
                .Sends<ConfigureFunctionApp>()
                .WithAuditActions(FunctionAudit.Updated)
                .Produces<UpdateFunctionAppResponse>(StatusCodes.Status202Accepted);

            return app;
        }
    }
}

public sealed record UpdateFunctionAppRequest(
    [FromRoute] string Name,
    [FromBody] UpdateFunctionAppRequestBody Body,
    [FromTenantHeader] string TenantId,
    [FromHeader(Name = ResourceETag.IfMatch)]
    string? IfMatch = null
)
{
    public ConfigureFunctionApp ToCommand() => new(
        TenantId,
        Name,
        Body.Spec,
        Body.Tags,
        Body.Placement?.ComputeProfile,
        ResourceETag.ParseIfMatch(IfMatch));
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateFunctionAppRequestBody(
    FunctionAppSpec Spec,
    ImmutableHashSet<string> Tags,
    UpdateFunctionAppPlacement? Placement = null
);

/// <summary>Without a compute profile the app keeps its own.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateFunctionAppPlacement(
    string? ComputeProfile = null
);

public sealed record UpdateFunctionAppResponse(
    string FunctionAppId,
    string RevisionId,
    int RevisionNumber,
    PlacementSummaryDto Placement
);
