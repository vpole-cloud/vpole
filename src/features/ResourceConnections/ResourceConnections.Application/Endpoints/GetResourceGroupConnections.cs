// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using MongoDB.Bson;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Request;
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Domain;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Mediator;
using Pole.Validation;
using Pole.Workloads;

namespace Pole.Features.ResourceConnections.Application.Endpoints;

/// <param name="Name">Null when the resource is not registered any more.</param>
public sealed record ConnectedResourceDto(
    string ResourceType,
    string ResourceId,
    string? Name,
    string ResourceGroupId
);

/// <param name="Status">
///     One status for every place of the connection: <c>Pending</c>, <c>Applied</c>, <c>Failed</c> when it fails in one
///     of them, <c>Suspended</c> while it waits for the restore of a deleted end, or <c>Deleting</c>.
/// </param>
/// <param name="FailureCode">The first failure among the places, also while the connection is being deleted.</param>
public sealed record ResourceGroupConnectionDto(
    string Id,
    string Name,
    ConnectedResourceDto Source,
    ConnectedResourceDto Destination,
    string Status,
    string? FailureCode,
    ResourceConnectionSuspensionDto? Suspension
);

/// <summary>
///     Reads the connections that start or end in one group. A connection belongs to the groups of both its resources,
///     so one with an end that the caller may not read is neither returned nor counted. A group that is missing or
///     hidden has no visible connection, and both answer with the same empty page.
/// </summary>
[RequiresTenantPermission(ResourceConnectionsPermissions.Read)]
public sealed record GetResourceGroupConnectionsRequest
    : IMediatorRequest<GetResourceGroupConnectionsOutcome>, ITenantReadScopedOperation
{
    [FromRoute] public string ResourceGroupId { get; init; } = "";
    [FromQuery] public int PageNumber { get; init; } = 1;
    [FromQuery] public int PageSize { get; init; } = 20;
    [FromTenantHeader] public string TenantId { get; init; } = "";
}

public union GetResourceGroupConnectionsOutcome(PaginatedResponse<ResourceGroupConnectionDto>);

public sealed class GetResourceGroupConnectionsRequestValidator : AbstractValidator<GetResourceGroupConnectionsRequest>
{
    public GetResourceGroupConnectionsRequestValidator()
    {
        RuleFor(request => request.ResourceGroupId).MongoObjectId("Resource group ID");
        this.ValidatePage(request => request.PageNumber, request => request.PageSize);
    }
}

public sealed class GetResourceGroupConnectionsHandler(
    LoadResourceGroupConnectionsPage loadPage,
    LoadRegisteredResources loadResources,
    ITenantPermissionEvaluator permissions
) : IMediatorOutcomeHandler<GetResourceGroupConnectionsRequest, GetResourceGroupConnectionsOutcome>
{
    public async Task<GetResourceGroupConnectionsOutcome> HandleAsync(
        GetResourceGroupConnectionsRequest request,
        CancellationToken cancellationToken = default)
    {
        var page = await loadPage(
            permissions.ReadScopeFor(request),
            ObjectId.Parse(request.ResourceGroupId.Trim()).ToString(),
            request.PageNumber,
            request.PageSize,
            cancellationToken);
        var ends = page.Items
            .SelectMany(connection => new[] { Source(connection), Destination(connection) })
            .Distinct()
            .ToArray();
        var names = (await loadResources(new LoadRegisteredResourcesRequest(request.TenantId, ends), cancellationToken))
            .ToDictionary(
                resource => new RegisteredResourceIdentity(resource.ResourceTypeId, resource.ResourceId),
                resource => resource.DisplayName);
        return new PaginatedResponse<ResourceGroupConnectionDto>(
            page.Items.Select(ToConnection).ToArray(),
            page.TotalCount,
            request.PageNumber,
            request.PageSize);

        ResourceGroupConnectionDto ToConnection(ResourceConnection connection)
        {
            var state = connection.ToDto();
            return new ResourceGroupConnectionDto(
                connection.Id,
                connection.Name,
                Named(Source(connection), connection.SourceResourceGroupId),
                Named(Destination(connection), connection.DestinationResourceGroupId),
                state.Status,
                state.Targets.Select(target => target.FailureCode).FirstOrDefault(code => code is not null),
                state.Suspension);
        }

        ConnectedResourceDto Named(RegisteredResourceIdentity resource, string resourceGroupId) => new(
            resource.ResourceTypeId.Value,
            resource.ResourceId,
            names.GetValueOrDefault(resource),
            resourceGroupId);
    }

    private static RegisteredResourceIdentity Source(ResourceConnection connection) => new(
        ResourceTypeId.Create(connection.SourceResourceTypeId),
        connection.SourceResourceId);

    private static RegisteredResourceIdentity Destination(ResourceConnection connection) => new(
        ResourceTypeId.Create(connection.DestinationResourceTypeId),
        connection.DestinationResourceId);
}

public static class GetResourceGroupConnectionsEndpoint
{
    public static IEndpointRouteBuilder MapGetResourceGroupConnectionsEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/{ResourceGroupId}/connections",
                async (
                        IMediator mediator, [AsParameters] GetResourceGroupConnectionsRequest request,
                        CancellationToken cancellationToken) =>
                    (await mediator.Send(request, cancellationToken)).ToHttpResult(outcome => outcome switch
                    {
                        PaginatedResponse<ResourceGroupConnectionDto> page => Results.Ok(page),
                    }))
            .WithName("GetResourceGroupConnections")
            .WithSummary("Retrieves the connections that start or end in a resource group.")
            .Produces<PaginatedResponse<ResourceGroupConnectionDto>>();
        return app;
    }
}
