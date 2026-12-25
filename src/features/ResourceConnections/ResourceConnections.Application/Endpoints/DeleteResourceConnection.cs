// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.ResourceConnections.Application.Auditing;
using Pole.Features.ResourceConnections.Application.Commands;
using Pole.Mediator;

namespace Pole.Features.ResourceConnections.Application.Endpoints;

public static class DeleteResourceConnectionEndpoint
{
    public static IEndpointRouteBuilder MapDeleteResourceConnectionEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapDelete(
                "/{Name}",
                async (
                        IMediator mediator, [AsParameters] DeleteResourceConnectionRequest request,
                        CancellationToken cancellationToken) =>
                    (await mediator.Send(request.ToCommand(), cancellationToken)).ToHttpResult(outcome =>
                        outcome switch
                        {
                            ResourceConnectionSaved saved => Results.Accepted(
                                value: new DeleteResourceConnectionResponse(
                                    saved.ConnectionId,
                                    saved.Generation,
                                    "Deleting")),
                            ResourceConnectionCommandError error =>
                                ResourceConnectionHttpProblemMappings.MapCommandError(error),
                        }))
            .WithName("DeleteResourceConnection")
            .WithDescription(
                "Deletes the connection with this name; its network policies are removed afterwards. With If-Match, only " +
                "the version that GET /resource-connections/{id} returned as its ETag is deleted; otherwise the answer " +
                "is 412.")
            .Sends<DeleteResourceConnection>()
            .WithAuditActions(ResourceConnectionAudit.DeletionRequested)
            .Produces<DeleteResourceConnectionResponse>(StatusCodes.Status202Accepted);
        return app;
    }
}

public sealed record DeleteResourceConnectionRequest(
    [FromRoute] string Name,
    [FromTenantHeader] string TenantId,
    [FromHeader(Name = ResourceETag.IfMatch)] string? IfMatch = null
)
{
    public DeleteResourceConnection ToCommand() => new(TenantId, Name, ResourceETag.ParseIfMatch(IfMatch));
}

public sealed record DeleteResourceConnectionResponse(
    string Id,
    long Generation,
    string Status
);
