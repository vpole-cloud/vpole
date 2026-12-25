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

public static class DeleteSeaweedFSServiceEndpoint
{
    public static IEndpointRouteBuilder MapDeleteSeaweedFSServiceEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapDelete(
                "/{Name}",
                async (
                        [FromServices] IMediator mediator, [AsParameters] DeleteSeaweedFSServiceRequest request,
                        CancellationToken cancellationToken) =>
                    (await mediator.Send(request.ToCommand(), cancellationToken)).ToHttpResult(outcome =>
                        outcome switch
                        {
                            SeaweedFSSaved saved => Results.Accepted(
                                value: new DeleteSeaweedFSServiceResponse(saved.SeaweedFSId, saved.Placement)),
                            SeaweedFSCommandError error => SeaweedFSHttpMappings.MapCommandError(error),
                        }))
            .WithName("DeleteSeaweedFSService")
            .WithDescription(
                "Closes a SeaweedFS instance and removes its connections. Its data stays until the deletion deadline, " +
                "and a restore before then does not bring the connections back. When it has connections, " +
                "confirmedConnections must be the confirmation that GET /seaweedfs/{name}/deletion returned; a missing " +
                "or outdated one is a 409. With If-Match, only the version that a read returned as its ETag is " +
                "deleted; otherwise the answer is 412.")
            .Sends<DeleteSeaweedFS>()
            .WithAuditActions(SeaweedFSAudit.DeletionRequested)
            .Produces<DeleteSeaweedFSServiceResponse>(StatusCodes.Status202Accepted);
        return app;
    }
}

public sealed record DeleteSeaweedFSServiceRequest(
    [FromRoute] string Name,
    [FromTenantHeader] string TenantId,
    [FromQuery(Name = "confirmedConnections")] string? ConfirmedConnections = null,
    [FromHeader(Name = ResourceETag.IfMatch)] string? IfMatch = null
)
{
    public DeleteSeaweedFS ToCommand() => new(
        TenantId,
        Name,
        ResourceETag.ParseIfMatch(IfMatch),
        ConfirmedConnections);
}

public sealed record DeleteSeaweedFSServiceResponse(
    string Id,
    PlacementSummaryDto Placement
);
