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

/// <summary>The body has the shape of a <c>SeaweedFSService</c> declaration, without its group and target.</summary>
public static class UpdateSeaweedFSServiceEndpoint
{
    public static IEndpointRouteBuilder MapUpdateSeaweedFSServiceEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPut(
                "/{Name}",
                async (
                        [FromServices] IMediator mediator, [AsParameters] UpdateSeaweedFSServiceRequest request,
                        CancellationToken cancellationToken) =>
                    (await mediator.Send(request.ToCommand(), cancellationToken)).ToHttpResult(outcome => outcome switch
                    {
                        SeaweedFSSaved saved => Results.Accepted(
                            value: new UpdateSeaweedFSServiceResponse(saved.SeaweedFSId, saved.Placement)),
                        SeaweedFSCommandError error => SeaweedFSHttpMappings.MapCommandError(error),
                    }))
            .WithName("UpdateSeaweedFSService")
            .WithDescription(
                "Changes the tags of a SeaweedFS instance by its name. Every other field is fixed after creation: it may " +
                "be left out, and another value is a 422. An instance that is only prepared, because its repository " +
                "source was detached early, is started; with an existing metadata PostgreSQL it must name that cluster. " +
                "With If-Match, only the version that a read returned as its ETag is changed; otherwise the answer is 412.")
            .Sends<ConfigureSeaweedFS>()
            .WithAuditActions(SeaweedFSAudit.Updated)
            .Produces<UpdateSeaweedFSServiceResponse>(StatusCodes.Status202Accepted);
        return app;
    }
}

public sealed record UpdateSeaweedFSServiceRequest(
    [FromRoute] string Name,
    [FromBody] UpdateSeaweedFSServiceRequestBody Body,
    [FromTenantHeader] string TenantId,
    [FromHeader(Name = ResourceETag.IfMatch)]
    string? IfMatch = null
)
{
    public ConfigureSeaweedFS ToCommand() => new(
        TenantId,
        Name,
        Body.Tags,
        Body.Metadata?.PostgresCluster,
        Body.Mode,
        Body.Storage,
        Body.Placement?.ComputeProfile,
        ResourceETag.ParseIfMatch(IfMatch));
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateSeaweedFSServiceRequestBody(
    ImmutableHashSet<string> Tags,
    SeaweedFSMode? Mode = null,
    SeaweedFSStorageSpec? Storage = null,
    UpdateSeaweedFSServicePlacement? Placement = null,
    SeaweedFSMetadataSpec? Metadata = null
);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateSeaweedFSServicePlacement(
    string? ComputeProfile = null
);

public sealed record UpdateSeaweedFSServiceResponse(
    string Id,
    PlacementSummaryDto Placement
);
