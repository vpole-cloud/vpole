// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.WebServices.Application.Commands;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Domain;
using Pole.Mediator;
using CreateWebServiceCommand = Pole.Features.WebServices.Application.Commands.CreateWebService;

namespace Pole.Features.WebServices.Application.Endpoints;

/// <summary>The body has the shape of a <c>WebService</c> declaration and, like it, refers to resources by name.</summary>
public static class CreateWebServiceEndpoint
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapCreateWebServiceEndpoint()
        {
            app.MapPost(
                    "/",
                    async (
                            [FromServices] IMediator mediator, [AsParameters] CreateWebServiceRequest request,
                            CancellationToken cancellationToken) =>
                        (await mediator.Send(request.ToCommand(), cancellationToken)).ToHttpResult(outcome =>
                            outcome switch
                            {
                                WebServiceSaved saved => Results.Accepted(
                                    value: new CreateWebServiceResponse(saved.WebServiceId, saved.Placement!)),
                                WebServiceCommandError error => WebServiceHttpMappings.MapCommandError(error),
                            }))
                .WithName("CreateWebService")
                .WithDescription(
                    "Creates a web service in a resource group. With creationMode Image it starts at once; with " +
                    "SourceBuild it has no image and waits for its build configuration. Secrets and connections are " +
                    "added after the creation.")
                .Sends<CreateWebServiceCommand>()
                .WithAuditActions(WebServiceAudit.Created)
                .Produces<CreateWebServiceResponse>(StatusCodes.Status202Accepted);

            return app;
        }
    }
}

public sealed record CreateWebServiceRequest(
    [FromBody] CreateWebServiceRequestBody Body,
    [FromTenantHeader] string TenantId
)
{
    public CreateWebServiceCommand ToCommand() => new(
        TenantId,
        Body.Name,
        Body.ResourceGroup,
        Body.CreationMode,
        Body.Spec,
        Body.Tags,
        Body.Exposure,
        Body.Replicas,
        Body.Placement);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateWebServiceRequestBody(
    string Name,
    string ResourceGroup,
    WebServiceCommandSpec Spec,
    ImmutableHashSet<string> Tags,
    [property: JsonConverter(typeof(WebServiceExposureModeJsonConverter))]
    WebServiceExposureMode Exposure = WebServiceExposureMode.Private,
    WebServiceCreationMode CreationMode = WebServiceCreationMode.Image,
    int Replicas = 1,
    WebServicePlacementSpec? Placement = null
);

public sealed record CreateWebServiceResponse(
    string Id,
    PlacementSummaryDto Placement
);
