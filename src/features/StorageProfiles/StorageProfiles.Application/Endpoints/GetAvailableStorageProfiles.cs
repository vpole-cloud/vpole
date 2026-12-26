// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.StorageProfiles.Application.Catalog;
using Pole.Features.StorageProfiles.Application.Common;
using Pole.Features.StorageProfiles.Application.Discovery;
using Pole.Mediator;
using Pole.Validation;
using Pole.Workloads;
using static Pole.Features.StorageProfiles.Application.Common.StorageProfileHttpMappings;

namespace Pole.Features.StorageProfiles.Application.Endpoints;

[RequiresTenantPermission(StorageProfilesPermissions.Read)]
public sealed record GetAvailableStorageProfilesRequest(
    [FromQuery] string ResourceType,
    [FromTenantHeader] string TenantId
) : IMediatorRequest<GetAvailableStorageProfilesOutcome>, ITenantOperation;

public union GetAvailableStorageProfilesOutcome(
    IReadOnlyCollection<AvailableStorageProfileDto>,
    KubernetesStorageDiscoveryUnavailable);

public sealed class GetAvailableStorageProfilesHandler(
    ResolveOnlyDeploymentTarget resolveTarget,
    DiscoverKubernetesStorageClassNames discoverStorageClassNames,
    LoadAvailableStorageProfiles loadAvailableStorageProfiles
) : IMediatorOutcomeHandler<GetAvailableStorageProfilesRequest, GetAvailableStorageProfilesOutcome>
{
    public async Task<GetAvailableStorageProfilesOutcome> HandleAsync(
        GetAvailableStorageProfilesRequest request,
        CancellationToken cancellationToken = default)
    {
        var resourceType = ResourceTypeId.Create(request.ResourceType);
        // The list stays available during a pause: a resource that already runs can still grow its storage.
        if (await resolveTarget(
                new OnlyDeploymentTargetRequest(request.TenantId, resourceType, AlreadyRuns: true),
                cancellationToken) is not { } target)
            return Array.Empty<AvailableStorageProfileDto>();

        var storageClassesResult = await discoverStorageClassNames(target.Id, cancellationToken);
        if (storageClassesResult is KubernetesStorageDiscoveryUnavailable error)
            return error;

        var knownStorageClassNames = (IReadOnlySet<string>)storageClassesResult.Value;
        var profiles = await loadAvailableStorageProfiles(
            new StorageProfileAvailabilityQuery(request.TenantId, target.Id, resourceType),
            cancellationToken);

        return profiles.Where(profile => profile.TargetMappings.Any(mapping =>
                string.Equals(mapping.DeploymentTargetId, target.Id, StringComparison.Ordinal) &&
                knownStorageClassNames.Contains(mapping.StorageClassName)))
            .Select(profile => profile.ToAvailableDto())
            .ToArray();
    }
}

public sealed class GetAvailableStorageProfilesRequestValidator : AbstractValidator<GetAvailableStorageProfilesRequest>
{
    public GetAvailableStorageProfilesRequestValidator()
    {
        RuleFor(request => request.ResourceType)
            .Must(value => ResourceTypeId.TryCreate(value, out _))
            .WithMessage("Resource type is invalid.");
        RuleFor(request => request.TenantId).MongoObjectId(TenantHeaders.TenantId);
    }
}

public static class GetAvailableStorageProfilesEndpoint
{
    public static IEndpointRouteBuilder MapGetAvailableStorageProfilesEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/",
                async (
                    [AsParameters] GetAvailableStorageProfilesRequest request, IMediator mediator,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        IReadOnlyCollection<AvailableStorageProfileDto> profiles => Results.Ok(profiles),
                        KubernetesStorageDiscoveryUnavailable error => MapDiscoveryUnavailable(error),
                    });
                })
            .WithName("GetAvailableStorageProfiles")
            .Produces<IReadOnlyCollection<AvailableStorageProfileDto>>()
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return app;
    }
}
