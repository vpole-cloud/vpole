// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.Actors;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.WebServices.Application.Commands;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Domain;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Mediator;

namespace Pole.Features.WebServices.Application.Endpoints;

public static class GetWebServiceDeletion
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapGetWebServiceDeletionEndpoint()
        {
            app.MapGet(
                    "/{Name}/deletion",
                    async (
                            [FromServices] IMediator mediator, [AsParameters] GetWebServiceDeletionRequest request,
                            CancellationToken cancellationToken) =>
                        (await mediator.Send(request, cancellationToken)).ToHttpResult(outcome => outcome switch
                        {
                            ResourceDeletionConnections connections => Results.Ok(connections),
                            WebServiceNameNotFound missing => WebServiceHttpMappings.MapCommandError(
                                new WebServiceCommandError(missing)),
                        }))
                .WithName("GetWebServiceDeletion")
                .WithDescription(
                    "The connections that deleting the web service removes, and the value that confirms them. " +
                    "Connections of resource groups that the caller cannot read are only counted.")
                .Produces<ResourceDeletionConnections>();

            return app;
        }
    }
}

/// <summary>Only a caller who may delete the service learns how many connections are hidden from them.</summary>
[RequiresTenantPermission(WebServicesPermissions.Delete)]
public sealed record GetWebServiceDeletionRequest(
    [FromRoute] string Name,
    [FromTenantHeader] string TenantId
) : IMediatorRequest<GetWebServiceDeletionOutcome>, ITenantResourceByNameOperation<WebService>
{
    string ITenantResourceByNameOperation.ResourceName => Name;
}

public union GetWebServiceDeletionOutcome(ResourceDeletionConnections, WebServiceNameNotFound);

internal sealed class GetWebServiceDeletionHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    LoadResourceDeletionConnections loadConnections
) : IMediatorOutcomeHandler<GetWebServiceDeletionRequest, GetWebServiceDeletionOutcome>
{
    public async Task<GetWebServiceDeletionOutcome> HandleAsync(
        GetWebServiceDeletionRequest request,
        CancellationToken cancellationToken) => authorizedNames.IdOf(request, actors.Current) is { } webServiceId
        ? await loadConnections(
            new ResourceDeletionConnectionsRequest(
                request.TenantId,
                WebServiceResourceDeployment.ResourceType,
                webServiceId),
            cancellationToken)
        : new WebServiceNameNotFound(request.Name);
}
