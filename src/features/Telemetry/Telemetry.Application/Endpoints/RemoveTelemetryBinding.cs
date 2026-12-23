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
using Pole.Mediator;
using Pole.Validation;
using Pole.Workloads;
using static Pole.ASP.Helpers.ActorHttpProblemMappings;
using static Pole.Features.Telemetry.Application.Common.TelemetryBindingHttpMappings;

namespace Pole.Features.Telemetry.Application.Endpoints;

/// <summary>The resource follows its group's default again.</summary>
[RequiresTenantPermission(TelemetryPermissions.BindingsWrite)]
public sealed record RemoveTelemetryBindingRequest(
    [FromTenantHeader] string TenantId,
    [FromQuery] string ResourceType,
    [FromQuery] string ResourceId,
    [FromQuery] long ExpectedRevision
) : IMediatorRequest<RemoveTelemetryBindingOutcome>, ITenantNamedResourceOperation
{
    string ITenantNamedResourceOperation.ResourceTypeField => nameof(ResourceType);
}

public union RemoveTelemetryBindingOutcome(
    TelemetryBindingRemoved,
    TelemetryBindingMissing,
    TelemetryBindingRevisionConflict,
    TelemetryBindingGitOwned,
    ActorDeclined);

public sealed class RemoveTelemetryBindingValidator : AbstractValidator<RemoveTelemetryBindingRequest>
{
    public RemoveTelemetryBindingValidator()
    {
        RuleFor(request => request.ResourceType)
            .Must(value => ResourceTypeId.TryCreate(value, out _))
            .WithMessage("Use a valid resource type.");
        RuleFor(request => request.ResourceId).MongoObjectId("Resource ID");
        RuleFor(request => request.ExpectedRevision).GreaterThan(0);
    }
}

public sealed class RemoveTelemetryBindingHandler(
    TelemetryBindingWrites writes
) : IMediatorOutcomeHandler<RemoveTelemetryBindingRequest, RemoveTelemetryBindingOutcome>
{
    public async Task<RemoveTelemetryBindingOutcome> HandleAsync(
        RemoveTelemetryBindingRequest request,
        CancellationToken ct = default) => await writes.RemoveAsync(
            new RemoveTelemetryBindingCommand(
                request.TenantId,
                request.ResourceType,
                request.ResourceId,
                request.ExpectedRevision),
            ct) switch
        {
            TelemetryBindingRemoved removed => removed,
            TelemetryBindingMissing error => error,
            TelemetryBindingRevisionConflict error => error,
            TelemetryBindingGitOwned error => error,
            ActorDeclined declined => declined,
        };
}

public static class RemoveTelemetryBindingEndpoint
{
    public static IEndpointRouteBuilder MapRemoveTelemetryBinding(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapDelete(
                "/bindings",
                async (
                    IMediator mediator, [AsParameters] RemoveTelemetryBindingRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    TelemetryBindingRemoved => Results.NoContent(),
                    TelemetryBindingMissing error => MapBindingMissing(error),
                    TelemetryBindingRevisionConflict error => MapBindingRevisionConflict(error),
                    TelemetryBindingGitOwned error => MapBindingGitOwned(error),
                    ActorDeclined declined => MapActorDeclined(declined),
                }))
            .WithName("Telemetry.RemoveBinding")
            .WithAuditActions(TelemetryBindingAudit.BindingRemoved)
            .Produces(StatusCodes.Status204NoContent);
        return endpoints;
    }
}
