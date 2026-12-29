// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Telemetry.Application.Bindings;
using Pole.Features.Telemetry.Application.Common;
using Pole.Mediator;
using Pole.Validation;
using Pole.Workloads;
using static Pole.Features.Telemetry.Application.Common.TelemetryBindingHttpMappings;

namespace Pole.Features.Telemetry.Application.Endpoints;

/// <summary>Authorized in the resource's group. A resource without a binding answers with what its group gives it.</summary>
[RequiresTenantPermission(TelemetryPermissions.BindingsRead)]
public sealed record GetTelemetryBindingRequest(
    [FromTenantHeader] string TenantId,
    [FromQuery] string ResourceType,
    [FromQuery] string ResourceId
) : IMediatorRequest<GetTelemetryBindingOutcome>, ITenantNamedResourceOperation
{
    string ITenantNamedResourceOperation.ResourceTypeField => nameof(ResourceType);
}

public union GetTelemetryBindingOutcome(
    ResourceTelemetryDto,
    TelemetryResourceUnsupported,
    TelemetryResourceUnavailable);

public sealed class GetTelemetryBindingValidator : AbstractValidator<GetTelemetryBindingRequest>
{
    public GetTelemetryBindingValidator()
    {
        RuleFor(request => request.ResourceType)
            .Must(value => ResourceTypeId.TryCreate(value, out _))
            .WithMessage("Use a valid resource type.");
        RuleFor(request => request.ResourceId).MongoObjectId("Resource ID");
    }
}

public sealed class GetTelemetryBindingHandler(
    BindableTelemetryResources bindable,
    TelemetryBindingViews views
) : IMediatorOutcomeHandler<GetTelemetryBindingRequest, GetTelemetryBindingOutcome>
{
    public async Task<GetTelemetryBindingOutcome> HandleAsync(
        GetTelemetryBindingRequest request,
        CancellationToken ct = default)
    {
        if (!bindable.Contains(request.ResourceType))
            return new TelemetryResourceUnsupported();

        return await views.LoadAsync(request.TenantId, request.ResourceType, request.ResourceId, ct) is { } view
            ? view
            : new TelemetryResourceUnavailable();
    }
}

public static class GetTelemetryBindingEndpoint
{
    public static IEndpointRouteBuilder MapGetTelemetryBinding(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(
                "/bindings",
                async (
                    IMediator mediator, [AsParameters] GetTelemetryBindingRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    ResourceTelemetryDto value => Results.Ok(value).WithETag(value.Version()),
                    TelemetryResourceUnsupported error => MapResourceUnsupported(error),
                    TelemetryResourceUnavailable error => MapResourceUnavailable(error),
                }))
            .WithName("Telemetry.GetBinding")
            .Produces<ResourceTelemetryDto>();
        return endpoints;
    }
}
