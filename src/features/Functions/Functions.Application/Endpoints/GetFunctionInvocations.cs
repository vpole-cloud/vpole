// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.FunctionApps;
using Pole.Features.Functions.Application.Invocations;
using Pole.Features.Functions.Domain;
using Pole.Mediator;
using Pole.Validation;
using static Pole.Features.Functions.Application.Common.FunctionAppHttpMappings;

namespace Pole.Features.Functions.Application.Endpoints;

public static class GetFunctionInvocations
{
    public static IEndpointRouteBuilder MapGetFunctionInvocationsEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet(
                "/{Id}/invocations",
                async (
                    IMediator mediator, [AsParameters] GetFunctionInvocationsRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        IReadOnlyList<FunctionInvocationDto> invocations => Results.Ok(invocations),
                        FunctionAppNotFound notFound => MapNotFound(notFound),
                    });
                })
            .WithName("GetFunctionInvocations")
            .WithDescription(
                "Lists the timer runs that vPole keeps, newest first. With failedOnly=true it returns only runs that " +
                "finally failed. A run that waits for its next attempt or was skipped is not included, and a run that " +
                "a person retries leaves the list. startedBy names the person who started a run by hand and is null for a " +
                "planned one.")
            .Produces<IReadOnlyList<FunctionInvocationDto>>();
        return app;
    }
}

public sealed record FunctionInvocationDto(
    string Id,
    string RevisionId,
    string TriggerId,
    string HandlerName,
    int ScheduleVersion,
    DateTimeOffset ScheduledForUtc,
    bool IsPastDue,
    int MissedOccurrenceCount,
    FunctionInvocationState State,
    int AttemptNumber,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? AttemptStartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    DateTimeOffset? NextAttemptAtUtc,
    FunctionInvocationError? Error,
    FunctionInvocationStarter? StartedBy
);

[RequiresTenantPermission(FunctionsPermissions.LogsRead)]
public sealed record GetFunctionInvocationsRequest(
    [FromRoute] string Id,
    [FromQuery] int Take,
    [FromTenantHeader] string TenantId,
    [FromQuery] bool FailedOnly = false
) : IMediatorRequest<GetFunctionInvocationsOutcome>, ITenantResourceByIdOperation<FunctionApp>;

public union GetFunctionInvocationsOutcome(IReadOnlyList<FunctionInvocationDto>, FunctionAppNotFound);

public sealed class GetFunctionInvocationsHandler(
    LoadFunctionAppById loadFunctionAppById,
    LoadFunctionInvocations loadFunctionInvocations
) : IMediatorOutcomeHandler<GetFunctionInvocationsRequest, GetFunctionInvocationsOutcome>
{
    public async Task<GetFunctionInvocationsOutcome> HandleAsync(
        GetFunctionInvocationsRequest request,
        CancellationToken cancellationToken = default)
    {
        var app = await loadFunctionAppById(request.TenantId, request.Id, cancellationToken);
        if (app is null)
            return new FunctionAppNotFound(request.Id);
        var take = request.Take == 0 ? 50 : Math.Clamp(request.Take, 1, 200);
        var invocations = await loadFunctionInvocations(app, take, request.FailedOnly, cancellationToken);
        return invocations.Select(FunctionInvocationDtoFactory.Create).ToArray();
    }
}

public sealed class GetFunctionInvocationsRequestValidator : AbstractValidator<GetFunctionInvocationsRequest>
{
    public GetFunctionInvocationsRequestValidator()
    {
        RuleFor(request => request.Id).MongoObjectId("Function App ID");
        RuleFor(request => request.Take).InclusiveBetween(0, 200);
    }
}

file static class FunctionInvocationDtoFactory
{
    public static FunctionInvocationDto Create(FunctionInvocation invocation) => new(
        invocation.Id,
        invocation.RevisionId,
        invocation.TriggerId,
        invocation.HandlerName,
        invocation.ScheduleVersion,
        invocation.ScheduledForUtc,
        invocation.IsPastDue,
        invocation.MissedOccurrenceCount,
        invocation.State,
        invocation.AttemptNumber,
        invocation.CreatedAtUtc,
        invocation.UpdatedAtUtc,
        invocation.AttemptStartedAtUtc,
        invocation.CompletedAtUtc,
        invocation.NextAttemptAtUtc,
        invocation.Error,
        invocation.StartedBy);
}
