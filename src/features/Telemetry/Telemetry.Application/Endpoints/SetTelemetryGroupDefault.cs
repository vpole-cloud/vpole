// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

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

/// <summary><see cref="ExpectedRevision" /> is 0 for a group that has no default yet.</summary>
public sealed record SetTelemetryGroupDefaultBody(
    long ExpectedRevision,
    DestinationDeliveryInput Delivery
);

/// <summary>Authorized in the group, and with the permission to use the destination in the destination's group.</summary>
[RequiresTenantPermission(TelemetryPermissions.BindingsWrite)]
public sealed record SetTelemetryGroupDefaultRequest(
    [FromTenantHeader] string TenantId,
    [FromRoute] string ResourceGroupId,
    [FromBody] SetTelemetryGroupDefaultBody Body
) : IMediatorRequest<SetTelemetryGroupDefaultOutcome>, ITenantResourceOperation<TelemetryGroupDefault>,
    ITenantMultiResourceOperation
{
    string ITenantResourceOperation<TelemetryGroupDefault>.ResourceId => ResourceGroupId;

    IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets => [Body.Delivery.UseTarget()];
}

public union SetTelemetryGroupDefaultOutcome(
    TelemetryGroupDefaultDto,
    TelemetryGroupUnavailable,
    TelemetryGroupDefaultRevisionConflict,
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
                RuleFor(request => request.Body.ExpectedRevision).GreaterThanOrEqualTo(0);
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
                request.Body.ExpectedRevision,
                request.Body.Delivery.ToDomain()),
            ct) switch
        {
            TelemetryGroupDefault groupDefault => await views.FromAsync(groupDefault, ct),
            TelemetryGroupUnavailable error => error,
            TelemetryGroupDefaultRevisionConflict error => error,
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
                    TelemetryGroupDefaultDto value => Results.Ok(value),
                    TelemetryGroupUnavailable error => MapGroupUnavailable(error),
                    TelemetryGroupDefaultRevisionConflict error => MapGroupDefaultRevisionConflict(error),
                    TelemetryDestinationMissing error => MapDestinationMissing(error),
                    ActorDeclined declined => MapActorDeclined(declined),
                }))
            .WithName("Telemetry.SetGroupDefault")
            .WithAuditActions(TelemetryBindingAudit.DefaultSetAction)
            .Produces<TelemetryGroupDefaultDto>();
        return endpoints;
    }
}
