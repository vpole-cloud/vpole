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
using static Pole.ASP.Helpers.ActorHttpProblemMappings;
using static Pole.Features.Telemetry.Application.Common.TelemetryBindingHttpMappings;
using static Pole.Features.Telemetry.Application.Common.TelemetryDestinationHttpMappings;

namespace Pole.Features.Telemetry.Application.Endpoints;

/// <summary>An unknown field is refused, because an ignored condition of a client would look accepted.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SetTelemetryGroupDefaultBody(
    DestinationDeliveryInput Delivery
);

/// <summary>Authorized in the group, and with the permission to use the destination in the destination's group.</summary>
[RequiresTenantPermission(TelemetryPermissions.BindingsWrite)]
public sealed record SetTelemetryGroupDefaultRequest(
    [FromTenantHeader] string TenantId,
    [FromRoute] string ResourceGroupId,
    [FromBody] SetTelemetryGroupDefaultBody Body,
    [FromHeader(Name = ResourceETag.IfMatch)]
    string? IfMatch = null
) : IMediatorRequest<SetTelemetryGroupDefaultOutcome>, ITenantResourceOperation<TelemetryGroupDefault>,
    ITenantMultiResourceOperation
{
    string ITenantResourceOperation<TelemetryGroupDefault>.ResourceId => ResourceGroupId;

    IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets => [Body.Delivery.UseTarget()];
}

public union SetTelemetryGroupDefaultOutcome(
    TelemetryGroupDefaultDto,
    TelemetryGroupUnavailable,
    TelemetryGroupDefaultRevisionChanged,
    TelemetryDestinationMissing,
    ActorDeclined);

public sealed class SetTelemetryGroupDefaultValidator : AbstractValidator<SetTelemetryGroupDefaultRequest>
{
    public SetTelemetryGroupDefaultValidator()
    {
        RuleFor(request => request.ResourceGroupId).MongoObjectId("Resource group ID");
        RuleFor(request => request.Body).NotNull();
        When(
            request => request.Body is not null,
            () =>
            {
                RuleFor(request => request.Body.Delivery)
                    .NotNull()
                    .SetValidator(new DestinationDeliveryInputValidator());
            });
    }
}

public sealed class SetTelemetryGroupDefaultHandler(
    TelemetryGroupDefaultWrites writes,
    TelemetryBindingViews views
) : IMediatorOutcomeHandler<SetTelemetryGroupDefaultRequest, SetTelemetryGroupDefaultOutcome>
{
    public async Task<SetTelemetryGroupDefaultOutcome> HandleAsync(
        SetTelemetryGroupDefaultRequest request,
        CancellationToken ct = default) => await writes.SetAsync(
            new SetTelemetryGroupDefaultCommand(
                request.TenantId,
                request.ResourceGroupId,
                ResourceETag.ParseIfMatch(request.IfMatch),
                request.Body.Delivery.ToDomain()),
            ct) switch
        {
            TelemetryGroupDefault groupDefault => await views.FromAsync(groupDefault, ct),
            TelemetryGroupUnavailable error => error,
            TelemetryGroupDefaultRevisionChanged error => error,
            TelemetryDestinationMissing error => error,
            ActorDeclined declined => declined,
        };
}

public static class SetTelemetryGroupDefaultEndpoint
{
    public static IEndpointRouteBuilder MapSetTelemetryGroupDefault(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPut(
                "/group-defaults/{ResourceGroupId}",
                async (
                    IMediator mediator, [AsParameters] SetTelemetryGroupDefaultRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    TelemetryGroupDefaultDto value => Results.Ok(value).WithETag(value.Version()),
                    TelemetryGroupUnavailable error => MapGroupUnavailable(error),
                    TelemetryGroupDefaultRevisionChanged error => MapGroupDefaultRevisionChanged(error),
                    TelemetryDestinationMissing error => MapDestinationMissing(error),
                    ActorDeclined declined => MapActorDeclined(declined),
                }))
            .WithName("Telemetry.SetGroupDefault")
            .WithDescription(
                "If-Match is optional. With it, only the version that the read returned as its ETag is changed, also when " +
                "the group has no default yet; otherwise the answer is 412.")
            .WithAuditActions(TelemetryBindingAudit.DefaultSetAction)
            .Produces<TelemetryGroupDefaultDto>();
        return endpoints;
    }
}
