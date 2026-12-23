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
using Pole.Features.Telemetry.Application.Destinations;
using Pole.Features.Telemetry.Domain;
using Pole.Mediator;
using Pole.Validation;
using static Pole.ASP.Helpers.ActorHttpProblemMappings;
using static Pole.Features.Telemetry.Application.Common.TelemetryDestinationHttpMappings;

namespace Pole.Features.Telemetry.Application.Endpoints;

[RequiresTenantPermission(TelemetryPermissions.DestinationsDelete)]
public sealed record DeleteTelemetryDestinationRequest(
    [FromTenantHeader] string TenantId,
    [FromRoute] string Id,
    [FromQuery] long ExpectedRevision
) : IMediatorRequest<DeleteTelemetryDestinationOutcome>, ITenantResourceByIdOperation<TelemetryDestination>;

public union DeleteTelemetryDestinationOutcome(
    TelemetryDestinationDeleted,
    TelemetryDestinationMissing,
    TelemetryDestinationRevisionConflict,
    TelemetryDestinationGitOwned,
    TelemetryDestinationInUse,
    TelemetryDestinationRegistrationConflict,
    ActorDeclined);

public sealed class DeleteTelemetryDestinationValidator : AbstractValidator<DeleteTelemetryDestinationRequest>
{
    public DeleteTelemetryDestinationValidator()
    {
        RuleFor(request => request.Id).MongoObjectId("Resource ID");
        RuleFor(request => request.ExpectedRevision).GreaterThan(0);
    }
}

public sealed class DeleteTelemetryDestinationHandler(
    TelemetryDestinationWrites writes
) : IMediatorOutcomeHandler<DeleteTelemetryDestinationRequest, DeleteTelemetryDestinationOutcome>
{
    public async Task<DeleteTelemetryDestinationOutcome> HandleAsync(
        DeleteTelemetryDestinationRequest request,
        CancellationToken ct = default) => await writes.DeleteAsync(
            new DeleteTelemetryDestinationCommand(request.TenantId, request.Id, request.ExpectedRevision),
            ct) switch
        {
            TelemetryDestinationDeleted deleted => deleted,
            TelemetryDestinationMissing error => error,
            TelemetryDestinationRevisionConflict error => error,
            TelemetryDestinationGitOwned error => error,
            TelemetryDestinationInUse error => error,
            TelemetryDestinationRegistrationConflict error => error,
            ActorDeclined declined => declined,
        };
}

public static class DeleteTelemetryDestinationEndpoint
{
    public static IEndpointRouteBuilder MapDeleteTelemetryDestination(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapDelete(
                "/destinations/{Id}",
                async (
                    IMediator mediator, [AsParameters] DeleteTelemetryDestinationRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    TelemetryDestinationDeleted => Results.NoContent(),
                    TelemetryDestinationMissing error => MapDestinationMissing(error),
                    TelemetryDestinationRevisionConflict error => MapDestinationRevisionConflict(error),
                    TelemetryDestinationGitOwned error => MapDestinationGitOwned(error),
                    TelemetryDestinationInUse error => MapDestinationInUse(error),
                    TelemetryDestinationRegistrationConflict error => MapDestinationRegistrationConflict(error),
                    ActorDeclined declined => MapActorDeclined(declined),
                }))
            .WithName("Telemetry.DeleteDestination")
            .WithAuditActions(TelemetryAudit.DestinationDeleted)
            .Produces(StatusCodes.Status204NoContent);
        return endpoints;
    }
}
