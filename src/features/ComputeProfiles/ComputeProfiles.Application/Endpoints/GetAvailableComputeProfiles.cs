// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.ComputeProfiles.Application.Catalog;
using Pole.Features.ComputeProfiles.Application.Common;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Mediator;
using Pole.Validation;

namespace Pole.Features.ComputeProfiles.Application.Endpoints;

[RequiresTenantPermission(ComputeProfilesPermissions.Read)]
public sealed record GetAvailableComputeProfilesRequest(
    [FromQuery] string ResourceType,
    [FromTenantHeader] string TenantId
) : IMediatorRequest<GetAvailableComputeProfilesOutcome>, ITenantOperation;

public union GetAvailableComputeProfilesOutcome(IReadOnlyCollection<AvailableComputeProfileDto>);

public sealed class GetAvailableComputeProfilesHandler(
    ResolveOnlyDeploymentTarget resolveTarget,
    LoadAvailableComputeProfiles loadAvailableComputeProfiles
) : IMediatorOutcomeHandler<GetAvailableComputeProfilesRequest, GetAvailableComputeProfilesOutcome>
{
    public async Task<GetAvailableComputeProfilesOutcome> HandleAsync(
        GetAvailableComputeProfilesRequest request,
        CancellationToken cancellationToken = default)
    {
        var resourceType = ResourceTypeId.Create(request.ResourceType);
        // The list stays available during a pause: a resource that already runs can still change its profile.
        if (await resolveTarget(
                new OnlyDeploymentTargetRequest(request.TenantId, resourceType, AlreadyRuns: true),
                cancellationToken) is not { } target)
            return Array.Empty<AvailableComputeProfileDto>();

        var profiles = await loadAvailableComputeProfiles(
            new ComputeProfileAvailabilityQuery(request.TenantId, target.Id, resourceType),
            cancellationToken);
        return profiles.Select(profile => profile.ToAvailableDto()).ToArray();
    }
}

public sealed class GetAvailableComputeProfilesRequestValidator : AbstractValidator<GetAvailableComputeProfilesRequest>
{
    public GetAvailableComputeProfilesRequestValidator()
    {
        RuleFor(request => request.ResourceType)
            .Must(ComputeProfileRequestParsing.IsResourceType)
            .WithMessage("Resource type is invalid.");
        RuleFor(request => request.TenantId).MongoObjectId(TenantHeaders.TenantId);
    }
}

public static class GetAvailableComputeProfilesEndpoint
{
    public static IEndpointRouteBuilder MapGetAvailableComputeProfilesEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/available",
                async (
                    IMediator mediator, [AsParameters] GetAvailableComputeProfilesRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        IReadOnlyCollection<AvailableComputeProfileDto> profiles => Results.Ok(profiles),
                    });
                })
            .WithName("GetAvailableComputeProfiles")
            .Produces<IReadOnlyCollection<AvailableComputeProfileDto>>();
        return app;
    }
}
