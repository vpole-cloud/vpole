// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Telemetry.Application.Bindings;
using Pole.Features.Telemetry.Application.Common;
using Pole.Features.Telemetry.Domain;
using Pole.Mediator;
using Pole.Validation;
using static Pole.Features.Telemetry.Application.Common.TelemetryBindingHttpMappings;

namespace Pole.Features.Telemetry.Application.Endpoints;

[RequiresTenantPermission(TelemetryPermissions.BindingsRead)]
public sealed record GetTelemetryGroupDefaultRequest(
    [FromTenantHeader] string TenantId,
    [FromRoute] string ResourceGroupId
) : IMediatorRequest<GetTelemetryGroupDefaultOutcome>, ITenantResourceOperation<TelemetryGroupDefault>
{
    string ITenantResourceOperation<TelemetryGroupDefault>.ResourceId => ResourceGroupId;
}

public union GetTelemetryGroupDefaultOutcome(TelemetryGroupDefaultDto, TelemetryGroupDefaultMissing);

public sealed class GetTelemetryGroupDefaultValidator : AbstractValidator<GetTelemetryGroupDefaultRequest>
{
    public GetTelemetryGroupDefaultValidator() =>
        RuleFor(request => request.ResourceGroupId).MongoObjectId("Resource group ID");
}

public sealed class GetTelemetryGroupDefaultHandler(
    EffectiveTelemetryReads reads,
    TelemetryBindingViews views
) : IMediatorOutcomeHandler<GetTelemetryGroupDefaultRequest, GetTelemetryGroupDefaultOutcome>
{
    public async Task<GetTelemetryGroupDefaultOutcome> HandleAsync(
        GetTelemetryGroupDefaultRequest request,
        CancellationToken ct = default) =>
        await reads.LoadGroupDefaultAsync(request.TenantId, request.ResourceGroupId, ct) is { } groupDefault
            ? await views.FromAsync(groupDefault, ct)
            : new TelemetryGroupDefaultMissing();
}

public static class GetTelemetryGroupDefaultEndpoint
{
    public static IEndpointRouteBuilder MapGetTelemetryGroupDefault(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(
                "/group-defaults/{ResourceGroupId}",
                async (
                    IMediator mediator, [AsParameters] GetTelemetryGroupDefaultRequest request,
                    CancellationToken ct) => (await mediator.Send(request, ct)).ToHttpResult(outcome => outcome switch
                {
                    TelemetryGroupDefaultDto value => Results.Ok(value).WithETag(value.Version()),
                    // Authorization already answered for a group that is missing or hidden, so the tag reveals nothing.
                    TelemetryGroupDefaultMissing error => MapGroupDefaultMissing(error)
                        .WithETag(TelemetryChoiceVersions.NothingChosen(request.ResourceGroupId)),
                }))
            .WithName("Telemetry.GetGroupDefault")
            .Produces<TelemetryGroupDefaultDto>();
        return endpoints;
    }
}
