// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Features.Telemetry.Application.Common;
using Pole.Features.Telemetry.Application.Destinations;
using Pole.Features.Telemetry.Application.Exporter;
using Pole.Features.Telemetry.Domain;
using Pole.Mediator;
using Pole.Validation;
using static Pole.Features.Telemetry.Application.Common.TelemetryDestinationHttpMappings;

namespace Pole.Features.Telemetry.Application.Endpoints;

[RequiresTenantPermission(TelemetryPermissions.DestinationsRead)]
public sealed record GetTelemetryDestinationRequest(
    [FromTenantHeader] string TenantId,
    [FromRoute] string Id
) : IMediatorRequest<GetTelemetryDestinationOutcome>, ITenantResourceByIdOperation<TelemetryDestination>;

public union GetTelemetryDestinationOutcome(TelemetryDestinationDto, TelemetryDestinationMissing);

public sealed class GetTelemetryDestinationValidator : AbstractValidator<GetTelemetryDestinationRequest>
{
    public GetTelemetryDestinationValidator() => RuleFor(request => request.Id).MongoObjectId("Resource ID");
}

public sealed class GetTelemetryDestinationHandler(
    TelemetryDestinationReads reads,
    TelemetryDeliveryReads deliveries,
    IGitOpsMutations git
) : IMediatorOutcomeHandler<GetTelemetryDestinationRequest, GetTelemetryDestinationOutcome>
{
    public async Task<GetTelemetryDestinationOutcome>
        HandleAsync(GetTelemetryDestinationRequest request, CancellationToken ct = default) =>
        await reads.LoadAsync(request.TenantId, request.Id, ct) is { } destination
            ? TelemetryDestinationDto.From(
                destination,
                await git.StatusAsync(
                    new LoadGitResourceStatusRequest(
                        request.TenantId,
                        TelemetryDeclarationKinds.Destination,
                        destination.Id),
                    ct),
                (await deliveries.LoadAsync(request.TenantId, [destination.Id], ct))[destination.Id])
            : new TelemetryDestinationMissing();
}

public static class GetTelemetryDestinationEndpoint
{
    public static IEndpointRouteBuilder MapGetTelemetryDestination(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(
                "/destinations/{Id}",
                async (
                    IMediator mediator, [AsParameters] GetTelemetryDestinationRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    TelemetryDestinationDto value => Results.Ok(value),
                    TelemetryDestinationMissing error => MapDestinationMissing(error),
                }))
            .WithName("Telemetry.GetDestination")
            .Produces<TelemetryDestinationDto>();
        return endpoints;
    }
}
