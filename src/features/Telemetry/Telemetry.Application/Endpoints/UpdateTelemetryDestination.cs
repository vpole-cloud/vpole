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
using Pole.Features.Telemetry.Application.Common;
using Pole.Features.Telemetry.Application.Destinations;
using Pole.Features.Telemetry.Domain;
using Pole.Mediator;
using Pole.Validation;
using static Pole.ASP.Helpers.ActorHttpProblemMappings;
using static Pole.Features.Telemetry.Application.Common.TelemetryDestinationHttpMappings;

namespace Pole.Features.Telemetry.Application.Endpoints;

/// <summary>Only settings can change: the name, resource group and isolation scope are the destination's identity.</summary>
public sealed record UpdateTelemetryDestinationBody(
    long ExpectedRevision,
    TelemetryDestinationSettingsDto Settings
);

[RequiresTenantPermission(TelemetryPermissions.DestinationsWrite)]
public sealed record UpdateTelemetryDestinationRequest(
    [FromTenantHeader] string TenantId,
    [FromRoute] string Id,
    [FromBody] UpdateTelemetryDestinationBody Body
) : IMediatorRequest<UpdateTelemetryDestinationOutcome>, ITenantResourceByIdOperation<TelemetryDestination>,
    ITenantMultiResourceOperation
{
    IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets => Body.Settings.SecretTargets();
}

public union UpdateTelemetryDestinationOutcome(
    TelemetryDestinationDto,
    TelemetryDestinationMissing,
    TelemetryDestinationRevisionConflict,
    TelemetryDestinationGitOwned,
    TelemetryDestinationSecretAccessDenied,
    ActorDeclined);

public sealed class UpdateTelemetryDestinationValidator : AbstractValidator<UpdateTelemetryDestinationRequest>
{
    public UpdateTelemetryDestinationValidator()
    {
        RuleFor(request => request.Id).MongoObjectId("Resource ID");
        RuleFor(request => request.Body).NotNull();
        When(
            request => request.Body is not null,
            () =>
            {
                RuleFor(request => request.Body.ExpectedRevision).GreaterThan(0);
                RuleFor(request => request.Body.Settings)
                    .NotNull()
                    .SetValidator(new TelemetryDestinationSettingsValidator());
            });
    }
}

public sealed class UpdateTelemetryDestinationHandler(
    TelemetryDestinationWrites writes
) : IMediatorOutcomeHandler<UpdateTelemetryDestinationRequest, UpdateTelemetryDestinationOutcome>
{
    public async Task<UpdateTelemetryDestinationOutcome> HandleAsync(
        UpdateTelemetryDestinationRequest request,
        CancellationToken ct = default) => await writes.ChangeAsync(
            new ChangeTelemetryDestinationCommand(
                request.TenantId,
                request.Id,
                request.Body.ExpectedRevision,
                request.Body.Settings.ToDomain(),
                TelemetrySecretGrants.WithDestination),
            ct) switch
        {
            TelemetryDestination changed => TelemetryDestinationDto.From(changed),
            TelemetryDestinationMissing error => error,
            TelemetryDestinationRevisionConflict error => error,
            TelemetryDestinationGitOwned error => error,
            TelemetryDestinationSecretAccessDenied error => error,
            ActorDeclined declined => declined,
        };
}

public static class UpdateTelemetryDestinationEndpoint
{
    public static IEndpointRouteBuilder MapUpdateTelemetryDestination(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPut(
                "/destinations/{Id}",
                async (
                    IMediator mediator, [AsParameters] UpdateTelemetryDestinationRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    TelemetryDestinationDto value => Results.Ok(value),
                    TelemetryDestinationMissing error => MapDestinationMissing(error),
                    TelemetryDestinationRevisionConflict error => MapDestinationRevisionConflict(error),
                    TelemetryDestinationGitOwned error => MapDestinationGitOwned(error),
                    TelemetryDestinationSecretAccessDenied error => MapDestinationSecretAccessDenied(error),
                    ActorDeclined declined => MapActorDeclined(declined),
                }))
            .WithName("Telemetry.UpdateDestination")
            .WithAuditActions(TelemetryAudit.DestinationUpdated)
            .Produces<TelemetryDestinationDto>();
        return endpoints;
    }
}
