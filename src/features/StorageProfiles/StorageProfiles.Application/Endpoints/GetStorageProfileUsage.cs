// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.StorageProfiles.Application.Catalog;
using Pole.Features.StorageProfiles.Contracts;
using Pole.Mediator;
using Pole.Validation;
using static Pole.Features.StorageProfiles.Application.Common.StorageProfileHttpMappings;

namespace Pole.Features.StorageProfiles.Application.Endpoints;

public sealed record GetStorageProfileUsageRequest(
    [FromRoute] string Id
) : IMediatorRequest<GetStorageProfileUsageOutcome>, IPlatformOperation;

/// <summary>Counts over all tenants. It names no resource and no tenant, because the role gives no access to them.</summary>
public sealed record StorageProfileUsageDto(
    int Resources,
    int Tenants,
    int DeletedResources
);

public union GetStorageProfileUsageOutcome(StorageProfileUsageDto, StorageProfileNotFound);

public sealed class GetStorageProfileUsageHandler(
    LoadStorageProfileById loadProfile,
    CountStorageProfileUsage countUsage
) : IMediatorOutcomeHandler<GetStorageProfileUsageRequest, GetStorageProfileUsageOutcome>
{
    public async Task<GetStorageProfileUsageOutcome> HandleAsync(
        GetStorageProfileUsageRequest request,
        CancellationToken cancellationToken = default)
    {
        if (await loadProfile(request.Id, cancellationToken) is null)
            return new StorageProfileNotFound(request.Id);

        var usage = await countUsage(request.Id, cancellationToken);
        return new StorageProfileUsageDto(usage.Resources, usage.Tenants, usage.DeletedResources);
    }
}

public sealed class GetStorageProfileUsageRequestValidator : AbstractValidator<GetStorageProfileUsageRequest>
{
    public GetStorageProfileUsageRequestValidator() =>
        RuleFor(request => request.Id).MongoObjectId("Storage profile ID");
}

public static class GetStorageProfileUsageEndpoint
{
    public static IEndpointRouteBuilder MapGetStorageProfileUsageEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/profiles/{Id}/usage",
                async (
                    IMediator mediator, [AsParameters] GetStorageProfileUsageRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        StorageProfileUsageDto usage => Results.Ok(usage),
                        StorageProfileNotFound notFound => MapNotFound(notFound),
                    });
                })
            .WithName("GetStorageProfileUsage")
            .RequireAuthorization(Policy.Admin)
            .Produces<StorageProfileUsageDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);
        return app;
    }
}
