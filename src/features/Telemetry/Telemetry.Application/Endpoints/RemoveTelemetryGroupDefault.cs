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
using Pole.Features.Telemetry.Domain;
using Pole.Mediator;
using Pole.Validation;
using static Pole.ASP.Helpers.ActorHttpProblemMappings;
using static Pole.Features.Telemetry.Application.Common.TelemetryBindingHttpMappings;

namespace Pole.Features.Telemetry.Application.Endpoints;

[RequiresTenantPermission(TelemetryPermissions.BindingsWrite)]
public sealed record RemoveTelemetryGroupDefaultRequest(
    [FromTenantHeader] string TenantId,
    [FromRoute] string ResourceGroupId,
    [FromHeader(Name = ResourceETag.IfMatch)]
    string? IfMatch = null
) : IMediatorRequest<RemoveTelemetryGroupDefaultOutcome>, ITenantResourceOperation<TelemetryGroupDefault>
{
    string ITenantResourceOperation<TelemetryGroupDefault>.ResourceId => ResourceGroupId;
}

public union RemoveTelemetryGroupDefaultOutcome(
    TelemetryGroupDefaultRemoved,
    TelemetryGroupDefaultMissing,
    TelemetryGroupDefaultRevisionChanged,
    ActorDeclined);

public sealed class RemoveTelemetryGroupDefaultValidator : AbstractValidator<RemoveTelemetryGroupDefaultRequest>
{
    public RemoveTelemetryGroupDefaultValidator()
    {
        RuleFor(request => request.ResourceGroupId).MongoObjectId("Resource group ID");
    }
}

public sealed class RemoveTelemetryGroupDefaultHandler(
    TelemetryGroupDefaultWrites writes
) : IMediatorOutcomeHandler<RemoveTelemetryGroupDefaultRequest, RemoveTelemetryGroupDefaultOutcome>
{
    public async Task<RemoveTelemetryGroupDefaultOutcome> HandleAsync(
        RemoveTelemetryGroupDefaultRequest request,
        CancellationToken ct = default) => await writes.RemoveAsync(
            new RemoveTelemetryGroupDefaultCommand(
                request.TenantId,
                request.ResourceGroupId,
                ResourceETag.ParseIfMatch(request.IfMatch)),
            ct) switch
        {
            TelemetryGroupDefaultRemoved removed => removed,
            TelemetryGroupDefaultMissing error => error,
            TelemetryGroupDefaultRevisionChanged error => error,
            ActorDeclined declined => declined,
        };
}

public static class RemoveTelemetryGroupDefaultEndpoint
{
    public static IEndpointRouteBuilder MapRemoveTelemetryGroupDefault(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapDelete(
                "/group-defaults/{ResourceGroupId}",
                async (
                    IMediator mediator, [AsParameters] RemoveTelemetryGroupDefaultRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    TelemetryGroupDefaultRemoved => Results.NoContent(),
                    TelemetryGroupDefaultMissing error => MapGroupDefaultMissing(error),
                    TelemetryGroupDefaultRevisionChanged error => MapGroupDefaultRevisionChanged(error),
                    ActorDeclined declined => MapActorDeclined(declined),
                }))
            .WithName("Telemetry.RemoveGroupDefault")
            .WithDescription(
                "If-Match is optional. With it, only the version that the read returned as its ETag is removed; " +
                "otherwise the answer is 412.")
            .WithAuditActions(TelemetryBindingAudit.DefaultRemovedAction)
            .Produces(StatusCodes.Status204NoContent);
        return endpoints;
    }
}
