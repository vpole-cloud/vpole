// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceConnections.Application.Auditing;
using Pole.Features.ResourceConnections.Application.Commands;
using Pole.Mediator;

namespace Pole.Features.ResourceConnections.Application.Endpoints;

/// <summary>
///     The body has the shape of a <c>ResourceConnection</c> declaration and, like it, names both resources by kind and
///     name.
/// </summary>
public static class CreateResourceConnectionEndpoint
{
    public static IEndpointRouteBuilder MapCreateResourceConnectionEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/",
                async (
                        IMediator mediator, [AsParameters] CreateResourceConnectionRequest request,
                        CancellationToken cancellationToken) =>
                    (await mediator.Send(request.ToCommand(), cancellationToken)).ToHttpResult(outcome => outcome switch
                    {
                        ResourceConnectionSaved saved => Results.Accepted(
                            $"/api/v1/resource-connections/{saved.ConnectionId}",
                            new CreateResourceConnectionResponse(
                                saved.ConnectionId,
                                request.Body.Name,
                                request.Body.Endpoint,
                                saved.Generation,
                                "Pending")),
                        ResourceConnectionCommandError error => ResourceConnectionHttpProblemMappings.MapCommandError(
                            error),
                    }))
            .WithName("CreateResourceConnection")
            .WithDescription(
                "Lets the source reach one endpoint of the destination. Both are named by kind and name, as in a " +
                "ResourceConnection manifest, and the user needs the write permission in both resource groups.")
            .Sends<CreateResourceConnection>()
            .WithAuditActions(ResourceConnectionAudit.Created)
            .Produces<CreateResourceConnectionResponse>(StatusCodes.Status202Accepted);

        return app;
    }
}

public sealed record CreateResourceConnectionRequest(
    [FromBody] CreateResourceConnectionBody Body,
    [FromTenantHeader] string TenantId
)
{
    public CreateResourceConnection ToCommand() => new(
        TenantId,
        Body.Name,
        Body.Source,
        Body.Destination,
        Body.Endpoint);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateResourceConnectionBody(
    string Name,
    ResourceReference Source,
    ResourceReference Destination,
    string Endpoint
);

public sealed record CreateResourceConnectionResponse(
    string Id,
    string Name,
    string EndpointId,
    long Generation,
    string Status
);
