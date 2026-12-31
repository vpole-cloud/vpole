// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.SeaweedFS.Application.Commands;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Mediator;

namespace Pole.Features.SeaweedFS.Application.Endpoints.Services;

public static class RestoreSeaweedFSServiceEndpoint
{
    public static IEndpointRouteBuilder MapRestoreSeaweedFSServiceEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/{Name}/restore",
                async (
                        [FromServices] IMediator mediator, [AsParameters] RestoreSeaweedFSServiceRequest request,
                        CancellationToken cancellationToken) =>
                    (await mediator.Send(request.ToCommand(), cancellationToken)).ToHttpResult(outcome => outcome switch
                    {
                        SeaweedFSSaved saved => Results.Accepted(
                            value: new RestoreSeaweedFSServiceResponse(
                                saved.SeaweedFSId,
                                saved.Placement,
                                saved.LostConnections!)),
                        SeaweedFSCommandError error => SeaweedFSHttpMappings.MapCommandError(error),
                    }))
            .WithName("RestoreSeaweedFSService")
            .WithDescription(
                "Restores a deleted SeaweedFS instance with its connections by its name, until its deletion deadline. " +
                "lostConnections names those that cannot come back, because the endpoint that they used no longer " +
                "exists; connections of resource groups that the caller cannot read are only counted. With If-Match, " +
                "only the version that a read returned as its ETag is restored; otherwise the answer is 412.")
            .Sends<RestoreSeaweedFS>()
            .WithAuditActions(SeaweedFSAudit.Restored, ResourceConnectionAuditActions.DeletionRequested)
            .Produces<RestoreSeaweedFSServiceResponse>(StatusCodes.Status202Accepted);
        return app;
    }
}

public sealed record RestoreSeaweedFSServiceRequest(
    [FromRoute] string Name,
    [FromTenantHeader] string TenantId,
    [FromHeader(Name = ResourceETag.IfMatch)]
    string? IfMatch = null
)
{
    public RestoreSeaweedFS ToCommand() => new(TenantId, Name, ResourceETag.ParseIfMatch(IfMatch));
}

public sealed record RestoreSeaweedFSServiceResponse(
    string Id,
    PlacementSummaryDto Placement,
    LostResourceConnections LostConnections
);
