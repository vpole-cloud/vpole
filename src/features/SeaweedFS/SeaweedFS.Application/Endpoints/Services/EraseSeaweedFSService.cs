// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.SeaweedFS.Application.Commands;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Mediator;

namespace Pole.Features.SeaweedFS.Application.Endpoints.Services;

public static class EraseSeaweedFSServiceEndpoint
{
    public static IEndpointRouteBuilder MapEraseSeaweedFSServiceEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/{Name}/erase",
                async (
                        [FromServices] IMediator mediator, [AsParameters] EraseSeaweedFSServiceRequest request,
                        CancellationToken cancellationToken) =>
                    (await mediator.Send(request.ToCommand(), cancellationToken)).ToHttpResult(outcome => outcome switch
                    {
                        SeaweedFSSaved saved => Results.Accepted(
                            value: new EraseSeaweedFSServiceResponse(saved.SeaweedFSId, saved.Placement)),
                        SeaweedFSCommandError error => SeaweedFSHttpMappings.MapCommandError(error),
                    }))
            .WithName("EraseSeaweedFSService")
            .WithDescription(
                "Erases a deleted SeaweedFS instance and all its buckets now instead of at the deletion deadline. " +
                "Nobody can undo it. Repeating the request changes nothing. With If-Match, only the version that a " +
                "read returned as its ETag is erased; otherwise the answer is 412.")
            .Sends<EraseSeaweedFS>()
            .WithAuditActions(SeaweedFSAudit.ErasureRequested)
            .Produces<EraseSeaweedFSServiceResponse>(StatusCodes.Status202Accepted);
        return app;
    }
}

public sealed record EraseSeaweedFSServiceRequest(
    [FromRoute] string Name,
    [FromTenantHeader] string TenantId,
    [FromHeader(Name = ResourceETag.IfMatch)]
    string? IfMatch = null
)
{
    public EraseSeaweedFS ToCommand() => new(TenantId, Name, ResourceETag.ParseIfMatch(IfMatch));
}

public sealed record EraseSeaweedFSServiceResponse(
    string Id,
    PlacementSummaryDto Placement
);
