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

/// <summary>The body has the shape of a <c>RedisService</c> declaration and, like it, refers to resources by name.</summary>
public static class CreateRedisService
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapCreateRedisServiceEndpoint()
        {
            app.MapPost(
                    "/",
                    async (
                            [FromServices] IMediator mediator, [AsParameters] CreateRedisServiceRequest request,
                            CancellationToken cancellationToken) =>
                        (await mediator.Send(request.ToCommand(), cancellationToken)).ToHttpResult(outcome =>
                            outcome switch
                            {
                                RedisSaved saved => Results.Accepted(
                                    value: new CreateRedisServiceResponse(saved.RedisId, saved.Placement)),
                                RedisCommandError error => RedisHttpMappings.MapCommandError(error),
                            }))
                .WithName("CreateRedisService")
                .Sends<CreateRedis>()
                .WithAuditActions(RedisAudit.Created)
                .Produces<CreateRedisServiceResponse>(StatusCodes.Status202Accepted);

            return app;
        }
    }
}

public sealed record CreateRedisServiceRequest(
    [FromBody] CreateRedisServiceRequestBody Body,
    [FromTenantHeader] string TenantId
)
{
    public CreateRedis ToCommand() => new(
        TenantId,
        Body.Name,
        Body.ResourceGroup,
        Body.Storage,
        Body.Tags,
        Body.Placement);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateRedisServiceRequestBody(
    string Name,
    string ResourceGroup,
    RedisStorageSpec Storage,
    ImmutableHashSet<string> Tags,
    RedisPlacementSpec? Placement = null
);

public sealed record CreateRedisServiceResponse(
    string RedisId,
    PlacementSummaryDto Placement
);
