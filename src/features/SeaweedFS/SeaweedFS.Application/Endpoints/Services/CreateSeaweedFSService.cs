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
using Pole.Features.SeaweedFS.Application.Commands;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Domain;
using Pole.Mediator;

namespace Pole.Features.SeaweedFS.Application.Endpoints.Services;

/// <summary>The body has the shape of a <c>SeaweedFSService</c> declaration and, like it, refers to resources by name.</summary>
public static class CreateSeaweedFSServiceEndpoint
{
    public static IEndpointRouteBuilder MapCreateSeaweedFSServiceEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/",
                async (
                        [FromServices] IMediator mediator, [AsParameters] CreateSeaweedFSServiceRequest request,
                        CancellationToken cancellationToken) =>
                    (await mediator.Send(request.ToCommand(), cancellationToken)).ToHttpResult(outcome => outcome switch
                    {
                        SeaweedFSSaved saved => Results.Accepted(
                            value: new CreateSeaweedFSServiceResponse(saved.SeaweedFSId, saved.Placement)),
                        SeaweedFSCommandError error => SeaweedFSHttpMappings.MapCommandError(error),
                    }))
            .WithName("CreateSeaweedFSService")
            .Sends<CreateSeaweedFS>()
            .WithAuditActions(SeaweedFSAudit.Created)
            .Produces<CreateSeaweedFSServiceResponse>(StatusCodes.Status202Accepted);
        return app;
    }
}

public sealed record CreateSeaweedFSServiceRequest(
    [FromBody] CreateSeaweedFSServiceRequestBody Body,
    [FromTenantHeader] string TenantId
)
{
    public CreateSeaweedFS ToCommand() => new(
        TenantId,
        Body.Name,
        Body.ResourceGroup,
        Body.Mode,
        Body.Storage,
        Body.Tags,
        Body.Placement,
        Body.Metadata?.PostgresCluster);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateSeaweedFSServiceRequestBody(
    string Name,
    string ResourceGroup,
    // The mode is fixed after creation, so a body without it must not get the first one.
    [property: JsonRequired] SeaweedFSMode Mode,
    SeaweedFSStorageSpec Storage,
    ImmutableHashSet<string> Tags,
    SeaweedFSPlacementSpec? Placement = null,
    SeaweedFSMetadataSpec? Metadata = null
);

public sealed record CreateSeaweedFSServiceResponse(
    string SeaweedFSId,
    PlacementSummaryDto Placement
);
