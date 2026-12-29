// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json.Serialization;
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

/// <summary>The body has the shape of a <c>RedisService</c> declaration, without what is fixed after creation.</summary>
public static class UpdateRedisService
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapUpdateRedisServiceEndpoint()
        {
            app.MapPut(
                    "/{Name}",
                    async (
                            [FromServices] IMediator mediator, [AsParameters] UpdateRedisServiceRequest request,
                            CancellationToken cancellationToken) =>
                        (await mediator.Send(request.ToCommand(), cancellationToken)).ToHttpResult(outcome =>
                            outcome switch
                            {
                                RedisSaved saved => Results.Accepted(
                                    value: new UpdateRedisServiceResponse(saved.RedisId, saved.Placement)),
                                RedisCommandError error => RedisHttpMappings.MapCommandError(error),
                            }))
                .WithName("UpdateRedisService")
                .WithDescription(
                    "Changes a Redis service by its name. With If-Match, only the version that a read returned as its " +
                    "ETag is changed; otherwise the answer is 412.")
                .Sends<ConfigureRedis>()
                .WithAuditActions(RedisAudit.Updated)
                .Produces<UpdateRedisServiceResponse>(StatusCodes.Status202Accepted);

            return app;
        }
    }
}

public sealed record UpdateRedisServiceRequest(
    [FromRoute] string Name,
    [FromBody] UpdateRedisServiceRequestBody Body,
    [FromTenantHeader] string TenantId,
    [FromHeader(Name = ResourceETag.IfMatch)]
    string? IfMatch = null
)
{
    public ConfigureRedis ToCommand() => new(
        TenantId,
        Name,
        Body.Tags,
        Body.Placement?.ComputeProfile,
        Body.Storage,
        ResourceETag.ParseIfMatch(IfMatch));
}

/// <summary>Without a compute profile or storage, the service keeps the current one.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateRedisServiceRequestBody(
    ImmutableHashSet<string> Tags,
    UpdateRedisServicePlacement? Placement = null,
    RedisStorageSpec? Storage = null
);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateRedisServicePlacement(
    string? ComputeProfile = null
);

public sealed record UpdateRedisServiceResponse(
    string Id,
    PlacementSummaryDto Placement
);
