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
using Pole.Features.ResourceConnections.Application.Connections;
using Pole.Features.ResourceConnections.Application.Topology;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Mediator;
using Pole.Validation;
using Pole.Workloads;
using static Pole.Features.ResourceConnections.Application.ResourceConnectionHttpProblemMappings;

namespace Pole.Features.ResourceConnections.Application.Endpoints;

[RequiresTenantPermission(ResourceConnectionsPermissions.Read)]
public sealed record GetResourceConnectionEndpointsRequest(
    [FromQuery] string ResourceType,
    [FromQuery] string ResourceId,
    [FromTenantHeader] string TenantId,
    [FromQuery] string? SourceResourceType = null,
    [FromQuery] string? SourceResourceId = null
) : IMediatorRequest<GetResourceConnectionEndpointsOutcome>, ITenantNamedResourceOperation,
    ITenantMultiResourceOperation
{
    // Discovery reads the destination in its group and, when the source is named, the source in its own group.
    string ITenantNamedResourceOperation.ResourceType => ResourceType ?? "";

    string ITenantNamedResourceOperation.ResourceId => ResourceId ?? "";

    string ITenantNamedResourceOperation.ResourceTypeField => "resourceType";

    IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets =>
        SourceResourceType is null
            ? []
            :
            [
                ResourceTarget.Named(
                    SourceResourceType,
                    SourceResourceId ?? "",
                    ResourceConnectionsPermissions.Read,
                    "sourceResourceType"),
            ];
}

public sealed record ConnectionEndpointMetadata(
    string Id,
    string DisplayName,
    string Protocol,
    string Transport,
    int Port,
    IReadOnlyList<ResourceConnectionConfigurationField> Configuration
);

public sealed record ConnectionEndpointTopology(
    string Status,
    string? ReasonCode = null
);

public sealed record ResourceConnectionEndpointsDto(
    string ResourceType,
    string ResourceId,
    string DisplayName,
    string Availability,
    IReadOnlyList<ConnectionEndpointMetadata> Endpoints,
    ConnectionEndpointTopology Topology
);

public union GetResourceConnectionEndpointsOutcome(ResourceConnectionEndpointsDto, ConnectionResourceMissing);

public sealed class GetResourceConnectionEndpointsValidator : AbstractValidator<GetResourceConnectionEndpointsRequest>
{
    public GetResourceConnectionEndpointsValidator()
    {
        RuleFor(request => request.ResourceType).Must(value => ResourceTypeId.TryCreate(value, out _));
        RuleFor(request => request.ResourceId).MongoObjectId("Resource ID");
        When(
            request => request.SourceResourceType is not null || request.SourceResourceId is not null,
            () =>
            {
                RuleFor(request => request.SourceResourceType)
                    .NotEmpty()
                    .Must(value => ResourceTypeId.TryCreate(value, out _));
                RuleFor(request => request.SourceResourceId).NotEmpty().MongoObjectId("Source resource ID");
            });
    }
}

public sealed class GetResourceConnectionEndpointsHandler(
    LoadRegisteredResource loadResource,
    ResourceConnectionEndpointCatalog catalog,
    LoadResourceDeploymentSet loadPlacements
) : IMediatorOutcomeHandler<GetResourceConnectionEndpointsRequest, GetResourceConnectionEndpointsOutcome>
{
    public async Task<GetResourceConnectionEndpointsOutcome> HandleAsync(
        GetResourceConnectionEndpointsRequest request,
        CancellationToken cancellationToken = default)
    {
        var type = ResourceTypeId.Create(request.ResourceType);
        var id = ObjectId.Parse(request.ResourceId).ToString();
        var resource = await loadResource(
            new LoadRegisteredResourceRequest(TenantId: request.TenantId, ResourceTypeId: type, ResourceId: id),
            cancellationToken: cancellationToken);
        if (resource is null)
            return new ConnectionResourceMissing();
        ResourceTypeId? sourceType = null;
        string? sourceId = null;
        if (request.SourceResourceType is not null)
        {
            sourceType = ResourceTypeId.Create(request.SourceResourceType);
            sourceId = ObjectId.Parse(request.SourceResourceId!).ToString();
            if (await loadResource(
                    new LoadRegisteredResourceRequest(
                        TenantId: request.TenantId,
                        ResourceTypeId: sourceType.Value,
                        ResourceId: sourceId),
                    cancellationToken: cancellationToken) is null)
                return new ConnectionResourceMissing();
        }

        var supported = catalog.SupportsDestination(type);
        var published = supported
            ? await catalog.LoadAvailableAsync(request.TenantId, type, id, cancellationToken)
            : null;
        if (supported && published is null)
            return new ConnectionResourceMissing();
        var topology = new ConnectionEndpointTopology("NotEvaluated");
        if (sourceType is not null)
        {
            if (!catalog.SupportsSource(sourceType.Value))
            {
                topology = new ConnectionEndpointTopology("Ineligible", "SourceUnsupported");
            }
            else if (!supported)
            {
                topology = new ConnectionEndpointTopology("Ineligible", "DestinationUnsupported");
            }
            else if (await catalog.LooksDeletedAsync(request.TenantId, sourceType.Value, sourceId!, cancellationToken))
            {
                topology = new ConnectionEndpointTopology("Ineligible", "SourceDeleted");
            }
            else
            {
                var source = await loadPlacements(
                    new LoadResourceDeploymentSetRequest(
                        TenantId: request.TenantId,
                        ResourceType: sourceType.Value,
                        ResourceId: sourceId!),
                    cancellationToken: cancellationToken);
                var destination = await loadPlacements(
                    new LoadResourceDeploymentSetRequest(
                        TenantId: request.TenantId,
                        ResourceType: type,
                        ResourceId: id),
                    cancellationToken: cancellationToken);
                var assessment = ResourceConnectionTopology.Evaluate(IsPlaced(source), IsPlaced(destination));
                topology = assessment == ConnectionTopologyKind.Eligible
                    ? new ConnectionEndpointTopology("Eligible")
                    : new ConnectionEndpointTopology("Ineligible", assessment.ToString());
            }
        }

        return new ResourceConnectionEndpointsDto(
            type.Value,
            id,
            resource.DisplayName,
            supported ? "Supported" : "Unsupported",
            published?.Endpoints
                .Select(endpoint => new ConnectionEndpointMetadata(
                    endpoint.Id,
                    endpoint.DisplayName,
                    endpoint.Protocol,
                    endpoint.Transport,
                    endpoint.ServicePort.Value,
                    endpoint.Configuration))
                .ToArray() ?? [],
            topology);
    }

    private static bool IsPlaced(IEnumerable<PlacementSummaryDto> placements) => placements.SingleOrDefault(item =>
        item.DesiredOperation != ResourceDeploymentDesiredOperation.Delete &&
        item.Status != ResourceDeploymentStatus.Deleted) is not null;
}

public static class GetResourceConnectionEndpointsEndpoint
{
    public static IEndpointRouteBuilder MapGetResourceConnectionEndpointsEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/endpoints",
                async (
                        IMediator mediator, [AsParameters] GetResourceConnectionEndpointsRequest request,
                        CancellationToken cancellationToken) =>
                    (await mediator.Send(request, cancellationToken)).ToHttpResult(outcome => outcome switch
                    {
                        ResourceConnectionEndpointsDto response => Results.Ok(response),
                        ConnectionResourceMissing missing => MapResourceMissing(missing),
                    }))
            .WithName("GetResourceConnectionEndpoints")
            .Produces<ResourceConnectionEndpointsDto>();
        return app;
    }
}
