// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using MongoDB.Bson;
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

public sealed record CreateTelemetryDestinationBody(
    string Name,
    string ResourceGroupId,
    string IsolationScopeId,
    TelemetryDestinationSettingsDto Settings
);

[RequiresTenantPermission(TelemetryPermissions.DestinationsWrite)]
public sealed record CreateTelemetryDestinationRequest(
    [FromTenantHeader] string TenantId,
    [FromBody] CreateTelemetryDestinationBody Body
) : IMediatorRequest<CreateTelemetryDestinationOutcome>, ITenantResourceGroupTarget, ITenantMultiResourceOperation
{
    string ITenantResourceGroupTarget.ResourceGroupId => Body.ResourceGroupId;

    IEnumerable<ResourceTarget> ITenantMultiResourceOperation.AdditionalTargets => Body.Settings.SecretTargets();
}

public union CreateTelemetryDestinationOutcome(
    TelemetryDestinationDto,
    TelemetryDestinationNameAlreadyExists,
    TelemetryDestinationScopeUnavailable,
    TelemetryDestinationRegistrationConflict,
    TelemetryDestinationSecretAccessDenied,
    ActorDeclined);

public sealed class CreateTelemetryDestinationValidator : AbstractValidator<CreateTelemetryDestinationRequest>
{
    public CreateTelemetryDestinationValidator()
    {
        RuleFor(request => request.Body).NotNull();
        When(
            request => request.Body is not null,
            () =>
            {
                RuleFor(request => request.Body.Name)
                    .Must(TelemetryDestinationFactory.IsValidName)
                    .WithMessage("Use a lowercase resource name of at most 63 characters.");
                RuleFor(request => request.Body.ResourceGroupId).MongoObjectId("Resource group ID");
                RuleFor(request => request.Body.IsolationScopeId).MongoObjectId("Isolation scope ID");
                RuleFor(request => request.Body.Settings)
                    .NotNull()
                    .SetValidator(new TelemetryDestinationSettingsValidator());
            });
    }
}

public sealed class CreateTelemetryDestinationHandler(
    TelemetryDestinationWrites writes,
    TimeProvider clock
) : IMediatorOutcomeHandler<CreateTelemetryDestinationRequest, CreateTelemetryDestinationOutcome>
{
    public async Task<CreateTelemetryDestinationOutcome> HandleAsync(
        CreateTelemetryDestinationRequest request,
        CancellationToken ct = default)
    {
        var destination = TelemetryDestinationFactory.Create(
            new TelemetryDestinationFactory.Placement(
                request.TenantId,
                request.Body.ResourceGroupId,
                request.Body.IsolationScopeId),
            request.Body.Name,
            request.Body.Settings.ToDomain(),
            new TelemetryDestinationFactory.CreateOptions(
                ObjectId.GenerateNewId().ToString(),
                clock.GetUtcNow().UtcDateTime));
        return await writes.CreateAsync(destination, TelemetrySecretGrants.WithDestination, ct) switch
        {
            TelemetryDestination created => TelemetryDestinationDto.From(created),
            TelemetryDestinationNameAlreadyExists error => error,
            TelemetryDestinationScopeUnavailable error => error,
            TelemetryDestinationRegistrationConflict error => error,
            TelemetryDestinationSecretAccessDenied error => error,
            ActorDeclined declined => declined,
        };
    }
}

public static class CreateTelemetryDestinationEndpoint
{
    public static IEndpointRouteBuilder MapCreateTelemetryDestination(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(
                "/destinations",
                async (
                    IMediator mediator, [AsParameters] CreateTelemetryDestinationRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    TelemetryDestinationDto value => Results.Created(
                        $"/api/v1/telemetry/destinations/{value.Id}",
                        value),
                    TelemetryDestinationNameAlreadyExists error => MapDestinationNameExists(error),
                    TelemetryDestinationScopeUnavailable error => MapDestinationScopeUnavailable(error),
                    TelemetryDestinationRegistrationConflict error => MapDestinationRegistrationConflict(error),
                    TelemetryDestinationSecretAccessDenied error => MapDestinationSecretAccessDenied(error),
                    ActorDeclined declined => MapActorDeclined(declined),
                }))
            .WithName("Telemetry.CreateDestination")
            .WithAuditActions(TelemetryAudit.DestinationCreated)
            .Produces<TelemetryDestinationDto>(StatusCodes.Status201Created);
        return endpoints;
    }
}
