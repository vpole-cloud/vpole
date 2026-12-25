// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.Actors;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.SeaweedFS.Application.Commands;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Domain;
using Pole.Mediator;

namespace Pole.Features.SeaweedFS.Application.Endpoints.Services;

public static class GetSeaweedFSServiceDeletionEndpoint
{
    public static IEndpointRouteBuilder MapGetSeaweedFSServiceDeletionEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/{Name}/deletion",
                async (
                        [FromServices] IMediator mediator, [AsParameters] GetSeaweedFSServiceDeletionRequest request,
                        CancellationToken cancellationToken) =>
                    (await mediator.Send(request, cancellationToken)).ToHttpResult(outcome => outcome switch
                    {
                        ResourceDeletionConnections connections => Results.Ok(connections),
                        SeaweedFSNameNotFound missing => SeaweedFSHttpMappings.MapCommandError(
                            new SeaweedFSCommandError(missing)),
                    }))
            .WithName("GetSeaweedFSServiceDeletion")
            .WithDescription(
                "The connections that deleting the SeaweedFS instance removes, and the value that confirms them. " +
                "Connections of resource groups that the caller cannot read are only counted.")
            .Produces<ResourceDeletionConnections>();
        return app;
    }
}

[RequiresTenantPermission(SeaweedFSPermissions.Delete)]
public sealed record GetSeaweedFSServiceDeletionRequest(
    [FromRoute] string Name,
    [FromTenantHeader] string TenantId
) : IMediatorRequest<GetSeaweedFSServiceDeletionOutcome>, ITenantResourceByNameOperation<SeaweedFSService>
{
    string ITenantResourceByNameOperation.ResourceName => Name;
}

public union GetSeaweedFSServiceDeletionOutcome(ResourceDeletionConnections, SeaweedFSNameNotFound);

internal sealed class GetSeaweedFSServiceDeletionHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    LoadResourceDeletionConnections loadConnections
) : IMediatorOutcomeHandler<GetSeaweedFSServiceDeletionRequest, GetSeaweedFSServiceDeletionOutcome>
{
    public async Task<GetSeaweedFSServiceDeletionOutcome> HandleAsync(
        GetSeaweedFSServiceDeletionRequest request,
        CancellationToken cancellationToken) =>
        authorizedNames.IdOf(request, actors.Current) is { } instanceId
            ? await loadConnections(
                new ResourceDeletionConnectionsRequest(
                    request.TenantId,
                    SeaweedFSResourceDeployment.ResourceType,
                    instanceId),
                cancellationToken)
            : new SeaweedFSNameNotFound(request.Name);
}
