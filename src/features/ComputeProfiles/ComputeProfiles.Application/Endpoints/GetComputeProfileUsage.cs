// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.ComputeProfiles.Application.Catalog;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Mediator;
using Pole.Validation;
using static Pole.Features.ComputeProfiles.Contracts.HttpMapping.ComputeProfileContractHttpMappings;

namespace Pole.Features.ComputeProfiles.Application.Endpoints;

public sealed record GetComputeProfileUsageRequest(
    [FromRoute(Name = "computeProfileId")] string ComputeProfileId
) : IMediatorRequest<GetComputeProfileUsageOutcome>, IPlatformOperation;

/// <summary>Counts over all tenants. It names no resource and no tenant, because the role gives no access to them.</summary>
public sealed record ComputeProfileUsageDto(
    int Resources,
    int Tenants,
    int DeletedResources
);

public union GetComputeProfileUsageOutcome(ComputeProfileUsageDto, ComputeProfileNotFound);

public sealed class GetComputeProfileUsageHandler(
    LoadComputeProfileById loadComputeProfileById,
    CountComputeProfileUsage countUsage
) : IMediatorOutcomeHandler<GetComputeProfileUsageRequest, GetComputeProfileUsageOutcome>
{
    public async Task<GetComputeProfileUsageOutcome> HandleAsync(
        GetComputeProfileUsageRequest request,
        CancellationToken cancellationToken = default)
    {
        if (await loadComputeProfileById(request.ComputeProfileId, cancellationToken) is null)
            return new ComputeProfileNotFound(request.ComputeProfileId);

        var usage = await countUsage(request.ComputeProfileId, cancellationToken);
        return new ComputeProfileUsageDto(usage.Resources, usage.Tenants, usage.DeletedResources);
    }
}

public sealed class GetComputeProfileUsageRequestValidator : AbstractValidator<GetComputeProfileUsageRequest>
{
    public GetComputeProfileUsageRequestValidator() =>
        RuleFor(request => request.ComputeProfileId).MongoObjectId("Compute profile ID");
}

public static class GetComputeProfileUsageEndpoint
{
    public static IEndpointRouteBuilder MapGetComputeProfileUsageEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/{computeProfileId}/usage",
                async (
                    IMediator mediator, [AsParameters] GetComputeProfileUsageRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        ComputeProfileUsageDto usage => Results.Ok(usage),
                        ComputeProfileNotFound notFound => MapNotFound(notFound),
                    });
                })
            .WithName("GetComputeProfileUsage")
            .Produces<ComputeProfileUsageDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);
        return app;
    }
}
