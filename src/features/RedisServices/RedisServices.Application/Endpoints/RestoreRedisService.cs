// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.RedisServices.Application.Commands;
using Pole.Features.RedisServices.Application.Common;
using Pole.Mediator;

namespace Pole.Features.RedisServices.Application.Endpoints;

public static class RestoreRedisServiceEndpoint
{
    public static IEndpointRouteBuilder MapRestoreRedisServiceEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/{Name}/restore",
                async (
                        [FromServices] IMediator mediator, [AsParameters] RestoreRedisServiceRequest request,
                        CancellationToken cancellationToken) =>
                    (await mediator.Send(request.ToCommand(), cancellationToken)).ToHttpResult(outcome => outcome switch
                    {
                        RedisSaved saved => Results.Accepted(
                            value: new RestoreRedisServiceResponse(
                                saved.RedisId,
                                saved.Placement,
                                saved.LostConnections!)),
                        RedisCommandError error => RedisHttpMappings.MapCommandError(error),
                    }))
            .WithName("RestoreRedisService")
            .WithDescription(
                "Restores a deleted Redis service with its connections by its name, until its deletion deadline. " +
                "lostConnections names those that cannot come back, because the endpoint that they used no longer " +
                "exists; connections of resource groups that the caller cannot read are only counted. With If-Match, " +
                "only the version that a read returned as its ETag is restored; otherwise the answer is 412.")
            .Sends<RestoreRedis>()
            .WithAuditActions(RedisAudit.Restored, ResourceConnectionAuditActions.DeletionRequested)
            .Produces<RestoreRedisServiceResponse>(StatusCodes.Status202Accepted);
        return app;
    }
}

public sealed record RestoreRedisServiceRequest(
    [FromRoute] string Name,
    [FromTenantHeader] string TenantId,
    [FromHeader(Name = ResourceETag.IfMatch)]
    string? IfMatch = null
)
{
    public RestoreRedis ToCommand() => new(TenantId, Name, ResourceETag.ParseIfMatch(IfMatch));
}

public sealed record RestoreRedisServiceResponse(
    string Id,
    PlacementSummaryDto Placement,
    LostResourceConnections LostConnections
);
