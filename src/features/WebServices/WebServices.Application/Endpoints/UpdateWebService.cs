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
using Pole.Features.WebServices.Application.Configuration;
using Pole.Features.WebServices.Domain;
using Pole.Mediator;

namespace Pole.Features.WebServices.Application.Endpoints;

/// <summary>The body has the shape of a <c>WebService</c> declaration, without what is fixed after creation.</summary>
public static class UpdateWebService
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapUpdateWebServiceEndpoint()
        {
            app.MapPut(
                    "/{Name}",
                    async (
                            [FromServices] IMediator mediator, [AsParameters] UpdateWebServiceRequest request,
                            CancellationToken cancellationToken) =>
                        (await mediator.Send(request.ToCommand(), cancellationToken)).ToHttpResult(outcome =>
                            outcome switch
                            {
                                WebServiceSaved saved => Results.Accepted(
                                    value: new UpdateWebServiceResponse(
                                        saved.WebServiceId,
                                        saved.ActiveRevision,
                                        saved.Placement!)),
                                WebServiceCommandError error => WebServiceHttpMappings.MapCommandError(error),
                            }))
                .WithName("UpdateWebService")
                .WithDescription(
                    "Replaces the configuration of a web service by its name. Without connectionEnvironmentReferences " +
                    "the service keeps its connections, and without a compute profile it keeps the current one. Leave " +
                    "out the image exactly when a build delivers it. With If-Match, only the version that a read " +
                    "returned as its ETag is changed; otherwise the answer is 412.")
                .Sends<ConfigureWebService>()
                .WithAuditActions(WebServiceAudit.Updated)
                .Produces<UpdateWebServiceResponse>(StatusCodes.Status202Accepted);

            return app;
        }
    }
}

public sealed record UpdateWebServiceRequest(
    [FromRoute] string Name,
    [FromBody] UpdateWebServiceRequestBody Body,
    [FromTenantHeader] string TenantId,
    [FromHeader(Name = ResourceETag.IfMatch)]
    string? IfMatch = null
)
{
    public ConfigureWebService ToCommand() => new(
        TenantId,
        Name,
        Body.Spec,
        Body.Tags,
        Body.Exposure,
        Body.Replicas,
        Body.Placement?.ComputeProfile,
        ResourceETag.ParseIfMatch(IfMatch));
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateWebServiceRequestBody(
    WebServiceCommandSpec Spec,
    ImmutableHashSet<string> Tags,
    [property: JsonConverter(typeof(WebServiceExposureModeJsonConverter))]
    WebServiceExposureMode Exposure,
    int Replicas,
    UpdateWebServicePlacement? Placement = null
);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateWebServicePlacement(
    string? ComputeProfile = null
);

public sealed record UpdateWebServiceResponse(
    string Id,
    long ResourceRevision,
    PlacementSummaryDto Placement
);
