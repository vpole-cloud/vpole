// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Queries;
using Pole.Mediator;
using static Pole.Features.WebServices.Application.Common.WebServiceHttpMappings;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application.Endpoints.Deployments;

public static class GetWebServiceResourceDeployments
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapGetWebServiceResourceDeploymentsEndpoint()
        {
            app.MapGet(
                    "/{Id}/deployments",
                    async (
                            IMediator mediator, [AsParameters] GetWebServiceResourceDeploymentsRequest request,
                            CancellationToken cancellationToken) =>
                        (await mediator.Send(request, cancellationToken)).ToHttpResult(outcome => outcome switch
                        {
                            IReadOnlyList<PlacementSummaryDto> value => Results.Ok(value),
                            WebServiceNotFound error => MapError(error),
                        }))
                .WithName("GetWebServiceResourceDeployments")
                .Produces<IReadOnlyList<PlacementSummaryDto>>();
            return app;
        }
    }
}

public union GetWebServiceResourceDeploymentsOutcome(IReadOnlyList<PlacementSummaryDto>, WebServiceNotFound);

[RequiresTenantPermission(WebServicesPermissions.Read)]
public sealed record GetWebServiceResourceDeploymentsRequest(
    [FromRoute] string Id,
    [FromTenantHeader] string TenantId
) : IMediatorRequest<GetWebServiceResourceDeploymentsOutcome>, ITenantResourceOperation<WebService>
{
    string ITenantResourceOperation<WebService>.ResourceId => Id;
}

public sealed class GetWebServiceResourceDeploymentsHandler(
    LoadWebServiceById loadWebServiceById,
    LoadResourceDeploymentSet loadResourceDeploymentSet
) : IMediatorOutcomeHandler<GetWebServiceResourceDeploymentsRequest, GetWebServiceResourceDeploymentsOutcome>
{
    public async Task<GetWebServiceResourceDeploymentsOutcome> HandleAsync(
        GetWebServiceResourceDeploymentsRequest request,
        CancellationToken cancellationToken = default)
    {
        var webService = await loadWebServiceById(request.TenantId, request.Id, cancellationToken);
        if (webService is null)
            return new WebServiceNotFound(request.Id);

        return new GetWebServiceResourceDeploymentsOutcome(
            await loadResourceDeploymentSet(
                new LoadResourceDeploymentSetRequest(
                    TenantId: request.TenantId,
                    ResourceType: WebServiceResourceDeployment.ResourceType,
                    ResourceId: request.Id),
                cancellationToken: cancellationToken));
    }
}
