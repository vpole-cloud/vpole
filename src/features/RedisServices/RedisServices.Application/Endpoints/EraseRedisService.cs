// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.RedisServices.Application.Commands;
using Pole.Features.RedisServices.Application.Common;
using Pole.Mediator;

namespace Pole.Features.RedisServices.Application.Endpoints;

public static class EraseRedisServiceEndpoint
{
    public static IEndpointRouteBuilder MapEraseRedisServiceEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/{Name}/erase",
                async (
                        [FromServices] IMediator mediator, [AsParameters] EraseRedisServiceRequest request,
                        CancellationToken cancellationToken) =>
                    (await mediator.Send(request.ToCommand(), cancellationToken)).ToHttpResult(outcome => outcome switch
                    {
                        RedisSaved saved => Results.Accepted(
                            value: new EraseRedisServiceResponse(saved.RedisId, saved.Placement)),
                        RedisCommandError error => RedisHttpMappings.MapCommandError(error),
                    }))
            .WithName("EraseRedisService")
            .WithDescription(
                "Erases a deleted Redis service now instead of at the deletion deadline. " +
                "Nobody can undo it. Repeating the request changes nothing. With If-Match, only the version that a " +
                "read returned as its ETag is erased; otherwise the answer is 412.")
            .Sends<EraseRedis>()
            .WithAuditActions(RedisAudit.ErasureRequested)
            .Produces<EraseRedisServiceResponse>(StatusCodes.Status202Accepted);
        return app;
    }
}

public sealed record EraseRedisServiceRequest(
    [FromRoute] string Name,
    [FromTenantHeader] string TenantId,
    [FromHeader(Name = ResourceETag.IfMatch)]
    string? IfMatch = null
)
{
    public EraseRedis ToCommand() => new(TenantId, Name, ResourceETag.ParseIfMatch(IfMatch));
}

public sealed record EraseRedisServiceResponse(
    string Id,
    PlacementSummaryDto Placement
);
