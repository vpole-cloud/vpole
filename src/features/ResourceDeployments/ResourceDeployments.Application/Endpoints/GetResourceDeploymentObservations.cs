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
using Pole.Features.ResourceDeployments.Application.Observation;
using Pole.Features.ResourceDeployments.Application.Reconciliation;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Mediator;
using Pole.Validation;

namespace Pole.Features.ResourceDeployments.Application.Endpoints;

/// <summary>
///     Observes the named deployments that the caller may read. An ID that is missing or hidden is left out, so the
///     answer does not tell one from the other. The answer keeps the order of the request, and the first IDs are read
///     first.
/// </summary>
[RequiresTenantPermission(ResourceDeploymentsPermissions.Read)]
public sealed record GetResourceDeploymentObservationsRequest
    : IMediatorRequest<GetResourceDeploymentObservationsOutcome>, ITenantReadScopedOperation
{
    [FromQuery] public string[] DeploymentId { get; init; } = [];
    [FromTenantHeader] public string TenantId { get; init; } = "";
}

public sealed record ResourceDeploymentObservationsResult(
    IReadOnlyList<ResourceDeploymentObservationDto> Items
);

public union GetResourceDeploymentObservationsOutcome(ResourceDeploymentObservationsResult);

public sealed class GetResourceDeploymentObservationsValidator
    : AbstractValidator<GetResourceDeploymentObservationsRequest>
{
    public GetResourceDeploymentObservationsValidator()
    {
        RuleFor(request => request.DeploymentId)
            .NotEmpty()
            .Must(ids => ids.Length <= ObserveResourceDeployments.MaximumDeployments)
            .WithMessage(
                $"At most {ObserveResourceDeployments.MaximumDeployments} deployments can be observed at once.");
        RuleForEach(request => request.DeploymentId).MongoObjectId("Deployment ID");
        RuleFor(request => request.TenantId).MongoObjectId(TenantHeaders.TenantId);
    }
}

public sealed class GetResourceDeploymentObservationsHandler(
    ResourceDeploymentOperationsPersistence persistence,
    ObserveResourceDeployments observe,
    ITenantPermissionEvaluator permissions
) : IMediatorOutcomeHandler<GetResourceDeploymentObservationsRequest, GetResourceDeploymentObservationsOutcome>
{
    public async Task<GetResourceDeploymentObservationsOutcome> HandleAsync(
        GetResourceDeploymentObservationsRequest request,
        CancellationToken cancellationToken = default)
    {
        var deployments = await persistence.LoadVisibleAsync(
            permissions.ReadScopeFor(request),
            request.DeploymentId.Select(id => ObjectId.Parse(id.Trim()).ToString()).ToArray(),
            cancellationToken);
        return new ResourceDeploymentObservationsResult(await observe.InvokeAsync(deployments, cancellationToken));
    }
}

public static class GetResourceDeploymentObservationsEndpoint
{
    public static IEndpointRouteBuilder MapGetResourceDeploymentObservationsEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/observations",
                async (
                        IMediator mediator, [AsParameters] GetResourceDeploymentObservationsRequest request,
                        CancellationToken cancellationToken) =>
                    (await mediator.Send(request, cancellationToken)).ToHttpResult(outcome => outcome switch
                    {
                        ResourceDeploymentObservationsResult result => Results.Ok(result.Items),
                    }))
            .WithName("GetResourceDeploymentObservations")
            .WithSummary("Observes several deployments; each one answers for itself.")
            .Produces<IReadOnlyList<ResourceDeploymentObservationDto>>();
        return app;
    }
}
