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
using Pole.Features.Request;
using Pole.Features.Telemetry.Application.Common;
using Pole.Features.Telemetry.Application.Destinations;
using Pole.Features.Telemetry.Application.Exporter;
using Pole.Mediator;
using Pole.Validation;

namespace Pole.Features.Telemetry.Application.Endpoints;

[RequiresTenantPermission(TelemetryPermissions.DestinationsRead)]
public sealed record ListTelemetryDestinationsRequest(
    [FromTenantHeader] string TenantId,
    [FromQuery] int PageNumber = 1,
    [FromQuery] int PageSize = 20
) : IMediatorRequest<ListTelemetryDestinationsOutcome>, ITenantReadScopedOperation;

public union ListTelemetryDestinationsOutcome(PaginatedResponse<TelemetryDestinationDto>);

public sealed class ListTelemetryDestinationsValidator : AbstractValidator<ListTelemetryDestinationsRequest>
{
    public ListTelemetryDestinationsValidator()
    {
        this.ValidatePage(request => request.PageNumber, request => request.PageSize, 100);
    }
}

public sealed class ListTelemetryDestinationsHandler(
    TelemetryDestinationReads reads,
    TelemetryDeliveryReads deliveries,
    IGitOpsMutations git,
    ITenantPermissionEvaluator permissions
) : IMediatorOutcomeHandler<ListTelemetryDestinationsRequest, ListTelemetryDestinationsOutcome>
{
    public async Task<ListTelemetryDestinationsOutcome> HandleAsync(
        ListTelemetryDestinationsRequest request,
        CancellationToken ct = default)
    {
        var page = await reads.LoadPageAsync(
            permissions.ReadScopeFor(request),
            request.PageNumber,
            request.PageSize,
            ct);
        var states = await deliveries.LoadAsync(
            request.TenantId,
            page.Items.Select(destination => destination.Id).ToArray(),
            ct);
        var gitOps = await git.StatusesAsync(
            new LoadGitResourceStatusesRequest(
                request.TenantId,
                TelemetryDeclarationKinds.Destination,
                page.Items.Select(destination => destination.Id).ToArray()),
            ct);
        return new PaginatedResponse<TelemetryDestinationDto>(
            page.Items
                .Select(destination => TelemetryDestinationDto.From(
                    destination,
                    gitOps.GetValueOrDefault(destination.Id),
                    states[destination.Id]))
                .ToArray(),
            page.TotalCount,
            request.PageNumber,
            request.PageSize);
    }
}

public static class ListTelemetryDestinationsEndpoint
{
    public static IEndpointRouteBuilder MapListTelemetryDestinations(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(
                "/destinations",
                async (
                    IMediator mediator, [AsParameters] ListTelemetryDestinationsRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    PaginatedResponse<TelemetryDestinationDto> page => Results.Ok(page),
                }))
            .WithName("Telemetry.ListDestinations")
            .Produces<PaginatedResponse<TelemetryDestinationDto>>();
        return endpoints;
    }
}
