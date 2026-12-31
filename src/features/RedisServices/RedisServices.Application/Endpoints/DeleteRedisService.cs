// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.RedisServices.Application.Commands;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Mediator;

namespace Pole.Features.RedisServices.Application.Endpoints;

public static class DeleteRedisService
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapDeleteRedisServiceEndpoint()
        {
            app.MapDelete(
                    "/{Name}",
                    async (
                            [FromServices] IMediator mediator, [AsParameters] DeleteRedisServiceRequest request,
                            CancellationToken cancellationToken) =>
                        (await mediator.Send(request.ToCommand(), cancellationToken)).ToHttpResult(outcome =>
                            outcome switch
                            {
                                RedisSaved saved => Results.Accepted(
                                    value: new DeleteRedisServiceResponse(saved.RedisId, saved.Placement)),
                                RedisCommandError error => RedisHttpMappings.MapCommandError(error),
                            }))
                .WithName("DeleteRedisService")
                .WithDescription(
                    "Stops a Redis service and suspends its connections. Its data stays until the deletion deadline, and " +
                    "a restore before then opens the connections again. When it has connections, " +
                    "confirmedConnections must be the confirmation that GET /redis-services/{name}/deletion returned; a " +
                    "missing or outdated one is a 409. With If-Match, only the version that a read returned as its ETag " +
                    "is deleted; otherwise the answer is 412.")
                .Sends<DeleteRedis>()
                .WithAuditActions(RedisAudit.DeletionRequested)
                .Produces<DeleteRedisServiceResponse>(StatusCodes.Status202Accepted);

            return app;
        }
    }
}

public sealed record DeleteRedisServiceRequest(
    [FromRoute] string Name,
    [FromTenantHeader] string TenantId,
    [FromQuery(Name = "confirmedConnections")]
    string? ConfirmedConnections = null,
    [FromHeader(Name = ResourceETag.IfMatch)]
    string? IfMatch = null
)
{
    public DeleteRedis ToCommand() => new(TenantId, Name, ResourceETag.ParseIfMatch(IfMatch), ConfirmedConnections);
}

public sealed record DeleteRedisServiceResponse(
    string Id,
    PlacementSummaryDto Placement
);
