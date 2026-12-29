// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.Actors;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Domain;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Mediator;

namespace Pole.Features.Functions.Application.Endpoints;

public static class GetFunctionAppDeletion
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapGetFunctionAppDeletionEndpoint()
        {
            app.MapGet(
                    "/{Name}/deletion",
                    async (
                            [FromServices] IMediator mediator, [AsParameters] GetFunctionAppDeletionRequest request,
                            CancellationToken cancellationToken) =>
                        (await mediator.Send(request, cancellationToken)).ToHttpResult(outcome => outcome switch
                        {
                            ResourceDeletionConnections connections => Results.Ok(connections),
                            FunctionAppNameNotFound missing => FunctionAppHttpMappings.MapCommandError(
                                new FunctionCommandError(missing)),
                        }))
                .WithName("GetFunctionAppDeletion")
                .WithDescription(
                    "The connections that deleting the Function App removes, and the value that confirms them. " +
                    "Connections of resource groups that the caller cannot read are only counted.")
                .Produces<ResourceDeletionConnections>();

            return app;
        }
    }
}

[RequiresTenantPermission(FunctionsPermissions.Delete)]
public sealed record GetFunctionAppDeletionRequest(
    [FromRoute] string Name,
    [FromTenantHeader] string TenantId
) : IMediatorRequest<GetFunctionAppDeletionOutcome>, ITenantResourceByNameOperation<FunctionApp>
{
    string ITenantResourceByNameOperation.ResourceName => Name;
}

public union GetFunctionAppDeletionOutcome(ResourceDeletionConnections, FunctionAppNameNotFound);

internal sealed class GetFunctionAppDeletionHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    LoadResourceDeletionConnections loadConnections
) : IMediatorOutcomeHandler<GetFunctionAppDeletionRequest, GetFunctionAppDeletionOutcome>
{
    public async Task<GetFunctionAppDeletionOutcome> HandleAsync(
        GetFunctionAppDeletionRequest request,
        CancellationToken cancellationToken) => authorizedNames.IdOf(request, actors.Current) is { } functionAppId
        ? await loadConnections(
            new ResourceDeletionConnectionsRequest(
                request.TenantId,
                FunctionResourceDeployment.ResourceType,
                functionAppId),
            cancellationToken)
        : new FunctionAppNameNotFound(request.Name);
}
