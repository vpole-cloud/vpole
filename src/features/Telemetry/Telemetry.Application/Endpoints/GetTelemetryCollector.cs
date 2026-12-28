// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Telemetry.Application.Exporter;
using Pole.Features.Telemetry.Contracts;
using Pole.Mediator;

namespace Pole.Features.Telemetry.Application.Endpoints;

/// <summary>What is missing in the installation of the collector. It names no tenant and no destination.</summary>
public sealed record GetTelemetryCollectorRequest : IMediatorRequest<GetTelemetryCollectorOutcome>, IPlatformOperation;

public union GetTelemetryCollectorOutcome(TelemetryCollectorStatus);

public sealed class GetTelemetryCollectorHandler(
    InspectTelemetryCollector inspect,
    TelemetryDeliveryReads deliveries
) : IMediatorOutcomeHandler<GetTelemetryCollectorRequest, GetTelemetryCollectorOutcome>
{
    public async Task<GetTelemetryCollectorOutcome> HandleAsync(
        GetTelemetryCollectorRequest request,
        CancellationToken ct = default) => await inspect(ct) with
    {
        DroppedWithOtherHeader = await deliveries.LoadDroppedWithOtherHeaderAsync(ct),
    };
}

public static class GetTelemetryCollectorEndpoint
{
    public static IEndpointRouteBuilder MapGetTelemetryCollector(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(
                "/collector",
                async (IMediator mediator, CancellationToken ct) =>
                    (await mediator.Send(new GetTelemetryCollectorRequest(), ct)).ToHttpResult(outcome => outcome switch
                    {
                        TelemetryCollectorStatus status => Results.Ok(status),
                    }))
            .WithName("Telemetry.GetCollector")
            .Produces<TelemetryCollectorStatus>();
        return endpoints;
    }
}
