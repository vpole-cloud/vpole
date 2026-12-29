// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.Telemetry.Application.Bindings;
using Pole.Features.Telemetry.Domain;
using Pole.Mediator;
using Pole.Validation;

namespace Pole.Features.Telemetry.Application.Endpoints;

public sealed record TelemetryGroupServiceDto(
    string ResourceType,
    string ResourceId,
    string Name
);

/// <param name="First">The first services by name, at most <see cref="MaximumNames" />.</param>
public sealed record TelemetryGroupServicesPartDto(
    int Count,
    IReadOnlyList<TelemetryGroupServiceDto> First
)
{
    public const int MaximumNames = 10;
}

/// <summary>The resources of a group that can send telemetry, by what a change of the group's default means to them.</summary>
/// <param name="FollowDefault">Without a choice of their own. They follow the default, also one that is set later.</param>
/// <param name="OwnDestination">They have chosen a destination themselves, which can be the same one.</param>
public sealed record TelemetryGroupServicesDto(
    TelemetryGroupServicesPartDto FollowDefault,
    TelemetryGroupServicesPartDto OwnDestination,
    TelemetryGroupServicesPartDto OptedOut
);

/// <summary>Authorized in the group, so the caller may read the binding of every resource in the answer.</summary>
[RequiresTenantPermission(TelemetryPermissions.BindingsRead)]
public sealed record GetTelemetryGroupServicesRequest(
    [FromTenantHeader] string TenantId,
    [FromRoute] string ResourceGroupId
) : IMediatorRequest<GetTelemetryGroupServicesOutcome>, ITenantResourceOperation<TelemetryGroupDefault>
{
    string ITenantResourceOperation<TelemetryGroupDefault>.ResourceId => ResourceGroupId;
}

public union GetTelemetryGroupServicesOutcome(TelemetryGroupServicesDto);

public sealed class GetTelemetryGroupServicesValidator : AbstractValidator<GetTelemetryGroupServicesRequest>
{
    public GetTelemetryGroupServicesValidator() =>
        RuleFor(request => request.ResourceGroupId).MongoObjectId("Resource group ID");
}

public sealed class GetTelemetryGroupServicesHandler(
    LoadRegisteredResourcesOfGroups loadGroups,
    BindableTelemetryResources bindable,
    EffectiveTelemetryReads effective
) : IMediatorOutcomeHandler<GetTelemetryGroupServicesRequest, GetTelemetryGroupServicesOutcome>
{
    public async Task<GetTelemetryGroupServicesOutcome> HandleAsync(
        GetTelemetryGroupServicesRequest request,
        CancellationToken ct = default)
    {
        var resources = (await loadGroups(
                new LoadRegisteredResourcesOfGroupsRequest(request.TenantId, [request.ResourceGroupId]),
                ct)).Where(resource => bindable.Contains(resource.ResourceTypeId.Value))
            .ToArray();
        var choices = await effective.LoadOwnChoicesAsync(request.TenantId, resources, ct);
        return new TelemetryGroupServicesDto(
            Part(delivery => delivery is null),
            Part(delivery => delivery is DestinationDelivery),
            Part(delivery => delivery is OptedOutDelivery));

        TelemetryGroupServicesPartDto Part(Func<TelemetryDelivery?, bool> belongs)
        {
            var part = resources.Where(resource => belongs(
                    choices.GetValueOrDefault(
                        new RegisteredResourceIdentity(resource.ResourceTypeId, resource.ResourceId))))
                .ToArray();
            return new TelemetryGroupServicesPartDto(
                part.Length,
                [
                    .. part.OrderBy(resource => resource.DisplayName, StringComparer.Ordinal)
                        .ThenBy(resource => resource.ResourceId, StringComparer.Ordinal)
                        .Take(TelemetryGroupServicesPartDto.MaximumNames)
                        .Select(resource => new TelemetryGroupServiceDto(
                            resource.ResourceTypeId.Value,
                            resource.ResourceId,
                            resource.DisplayName)),
                ]);
        }
    }
}

public static class GetTelemetryGroupServicesEndpoint
{
    public static IEndpointRouteBuilder MapGetTelemetryGroupServices(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(
                "/group-defaults/{ResourceGroupId}/services",
                async (
                    IMediator mediator, [AsParameters] GetTelemetryGroupServicesRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    TelemetryGroupServicesDto value => Results.Ok(value),
                }))
            .WithName("Telemetry.GetGroupServices")
            .Produces<TelemetryGroupServicesDto>();
        return endpoints;
    }
}
