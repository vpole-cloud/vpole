// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.Actors;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.RedisServices.Application.Commands;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.RedisServices.Domain;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Mediator;

namespace Pole.Features.RedisServices.Application.Endpoints;

public static class GetRedisServiceDeletion
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapGetRedisServiceDeletionEndpoint()
        {
            app.MapGet(
                    "/{Name}/deletion",
                    async (
                            [FromServices] IMediator mediator, [AsParameters] GetRedisServiceDeletionRequest request,
                            CancellationToken cancellationToken) =>
                        (await mediator.Send(request, cancellationToken)).ToHttpResult(outcome => outcome switch
                        {
                            ResourceDeletionConnections connections => Results.Ok(connections),
                            RedisNameNotFound missing => RedisHttpMappings.MapCommandError(
                                new RedisCommandError(missing)),
                        }))
                .WithName("GetRedisServiceDeletion")
                .WithDescription(
                    "The connections that deleting the Redis service removes, and the value that confirms them. " +
                    "Connections of resource groups that the caller cannot read are only counted.")
                .Produces<ResourceDeletionConnections>();

            return app;
        }
    }
}

/// <summary>Only a caller who may delete the service learns how many connections are hidden from them.</summary>
[RequiresTenantPermission(RedisServicesPermissions.Delete)]
public sealed record GetRedisServiceDeletionRequest(
    [FromRoute] string Name,
    [FromTenantHeader] string TenantId
) : IMediatorRequest<GetRedisServiceDeletionOutcome>, ITenantResourceByNameOperation<Redis>
{
    string ITenantResourceByNameOperation.ResourceName => Name;
}

public union GetRedisServiceDeletionOutcome(ResourceDeletionConnections, RedisNameNotFound);

internal sealed class GetRedisServiceDeletionHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    LoadResourceDeletionConnections loadConnections
) : IMediatorOutcomeHandler<GetRedisServiceDeletionRequest, GetRedisServiceDeletionOutcome>
{
    public async Task<GetRedisServiceDeletionOutcome> HandleAsync(
        GetRedisServiceDeletionRequest request,
        CancellationToken cancellationToken) =>
        authorizedNames.IdOf(request, actors.Current) is { } redisId
            ? await loadConnections(
                new ResourceDeletionConnectionsRequest(
                    request.TenantId,
                    RedisResourceDeployment.ResourceType,
                    redisId),
                cancellationToken)
            : new RedisNameNotFound(request.Name);
}
