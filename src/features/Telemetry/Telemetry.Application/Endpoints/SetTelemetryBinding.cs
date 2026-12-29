// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.Actors;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Telemetry.Application.Auditing;
using Pole.Features.Telemetry.Application.Bindings;
using Pole.Features.Telemetry.Application.Common;
using Pole.Features.Telemetry.Application.Destinations;
using Pole.Features.Telemetry.Domain;
using Pole.Mediator;
using Pole.Validation;
using Pole.Workloads;
using static Pole.ASP.Helpers.ActorHttpProblemMappings;
using static Pole.Features.Telemetry.Application.Common.TelemetryBindingHttpMappings;
using static Pole.Features.Telemetry.Application.Common.TelemetryDestinationHttpMappings;

namespace Pole.Features.Telemetry.Application.Endpoints;

/// <summary>An unknown field is refused, because an ignored condition of a client would look accepted.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SetTelemetryBindingBody(
    string ResourceType,
    string ResourceId,
    TelemetryDeliveryInput Delivery
);

/// <summary>
///     Authorized in the resource's group, and with the permission to use the destination in the destination's group.
///     Opting out names no destination, so it needs only the first.
/// </summary>
[RequiresTenantPermission(TelemetryPermissions.BindingsWrite)]
public sealed record SetTelemetryBindingRequest(
    [FromTenantHeader] string TenantId,
    [FromBody] SetTelemetryBindingBody Body,
    [FromHeader(Name = ResourceETag.IfMatch)]
    string? IfMatch = null
) : IMediatorRequest<SetTelemetryBindingOutcome>, ITenantNamedResourceOperation, ITenantMultiResourceOperation
{
    string ITenantNamedResourceOperation.ResourceType => Body.ResourceType;

    string ITenantNamedResourceOperation.ResourceId => Body.ResourceId;

    string ITenantNamedResourceOperation.ResourceTypeField =>
        $"{nameof(Body)}.{nameof(SetTelemetryBindingBody.ResourceType)}";

    IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets =>
        Body.Delivery switch
        {
            DestinationDeliveryInput delivery => [delivery.UseTarget()],
            OptedOutDeliveryInput => [],
        };
}

public union SetTelemetryBindingOutcome(
    ResourceTelemetryDto,
    TelemetryResourceUnsupported,
    TelemetryResourceUnavailable,
    TelemetryBindingRevisionChanged,
    TelemetryBindingGitOwned,
    TelemetryDestinationMissing,
    ActorDeclined);

public sealed class SetTelemetryBindingValidator : AbstractValidator<SetTelemetryBindingRequest>
{
    public SetTelemetryBindingValidator()
    {
        RuleFor(request => request.Body).NotNull();
        When(
            request => request.Body is not null,
            () =>
            {
                RuleFor(request => request.Body.ResourceType)
                    .Must(value => ResourceTypeId.TryCreate(value, out _))
                    .WithMessage("Use a valid resource type.");
                RuleFor(request => request.Body.ResourceId).MongoObjectId("Resource ID");
                RuleFor(request => request.Body.Delivery).NotNull();
                RuleFor(request => request.Body.Delivery as DestinationDeliveryInput)
                    .SetValidator(new DestinationDeliveryInputValidator()!)
                    .When(request => request.Body.Delivery is DestinationDeliveryInput)
                    .OverridePropertyName("Body.Delivery");
            });
    }
}

public sealed class SetTelemetryBindingHandler(
    TelemetryBindingWrites writes,
    TelemetryBindingViews views
) : IMediatorOutcomeHandler<SetTelemetryBindingRequest, SetTelemetryBindingOutcome>
{
    public async Task<SetTelemetryBindingOutcome> HandleAsync(
        SetTelemetryBindingRequest request,
        CancellationToken ct = default) => await writes.SetAsync(
            new SetTelemetryBindingCommand(
                request.TenantId,
                request.Body.ResourceType,
                request.Body.ResourceId,
                ResourceETag.ParseIfMatch(request.IfMatch),
                request.Body.Delivery.ToDomain()),
            ct) switch
        {
            TelemetryBinding binding => await views.LoadAsync(
                binding.TenantId,
                binding.ResourceType,
                binding.ResourceId,
                ct) is { } view
                ? view
                : new TelemetryResourceUnavailable(),
            TelemetryResourceUnsupported error => error,
            TelemetryResourceUnavailable error => error,
            TelemetryBindingRevisionChanged error => error,
            TelemetryBindingGitOwned error => error,
            TelemetryDestinationMissing error => error,
            ActorDeclined declined => declined,
        };
}

public static class SetTelemetryBindingEndpoint
{
    public static IEndpointRouteBuilder MapSetTelemetryBinding(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPut(
                "/bindings",
                async (
                    IMediator mediator, [AsParameters] SetTelemetryBindingRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    ResourceTelemetryDto value => Results.Ok(value).WithETag(value.Version()),
                    TelemetryResourceUnsupported error => MapResourceUnsupported(error),
                    TelemetryResourceUnavailable error => MapResourceUnavailable(error),
                    TelemetryBindingRevisionChanged error => MapBindingRevisionChanged(error),
                    TelemetryBindingGitOwned error => MapBindingGitOwned(error),
                    TelemetryDestinationMissing error => MapDestinationMissing(error),
                    ActorDeclined declined => MapActorDeclined(declined),
                }))
            .WithName("Telemetry.SetBinding")
            .WithDescription(
                "If-Match is optional. With it, only the version that the read returned as its ETag is changed, also when " +
                "nothing is chosen yet; otherwise the answer is 412.")
            .WithAuditActions(TelemetryBindingAudit.BindingSet)
            .Produces<ResourceTelemetryDto>();
        return endpoints;
    }
}
