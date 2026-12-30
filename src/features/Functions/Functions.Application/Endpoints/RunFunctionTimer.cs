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
using Pole.Features.Functions.Application.Auditing;
using Pole.Features.Functions.Application.Commands;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Invocations;
using Pole.Features.Functions.Domain;
using Pole.Mediator;
using static Pole.Features.Functions.Application.Common.FunctionAppHttpMappings;

namespace Pole.Features.Functions.Application.Endpoints;

public static class RunFunctionTimer
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapRunFunctionTimerEndpoint()
        {
            app.MapPost(
                    "/{Name}/handlers/{HandlerName}:run",
                    async (
                            [FromServices] IMediator mediator, [AsParameters] RunFunctionTimerRequest request,
                            CancellationToken cancellationToken) =>
                        (await mediator.Send(request, cancellationToken)).ToHttpResult(outcome => outcome switch
                        {
                            RunFunctionTimerResponse response => Results.Accepted(value: response),
                            FunctionAppNameNotFound missing => MapCommandError(new FunctionCommandError(missing)),
                            FunctionAppVersionChanged changed => MapCommandError(new FunctionCommandError(changed)),
                            StartFunctionInvocationError error => MapStartError(error),
                        }))
                .WithName("RunFunctionTimer")
                .WithDescription(
                    "Runs a timer of the active revision now, once. The schedule does not change. The same " +
                    "idempotencyKey always answers with the same run, so a repeated request starts nothing new. If the " +
                    "function cannot start, the run waits. With If-Match, only the Function App that the ETag was read " +
                    "from is run and another one with its name is a 412; a newer revision of the same app is not refused.")
                .WithAuditActions(FunctionAudit.InvocationStarted)
                .Produces<RunFunctionTimerResponse>(StatusCodes.Status202Accepted);

            return app;
        }
    }
}

public sealed record RunFunctionTimerBody(
    string IdempotencyKey
);

[RequiresTenantPermission(FunctionsPermissions.Write)]
public sealed record RunFunctionTimerRequest(
    [FromRoute] string Name,
    [FromRoute] string HandlerName,
    [FromTenantHeader] string TenantId,
    [FromBody] RunFunctionTimerBody Body,
    CurrentUser User,
    [FromHeader(Name = ResourceETag.IfMatch)]
    string? IfMatch = null
) : IMediatorRequest<RunFunctionTimerOutcome>, ITenantResourceByNameOperation<FunctionApp>
{
    string ITenantResourceByNameOperation.ResourceName => Name;
}

public sealed record RunFunctionTimerResponse(
    string InvocationId
);

public union RunFunctionTimerOutcome(
    RunFunctionTimerResponse,
    FunctionAppNameNotFound,
    FunctionAppVersionChanged,
    StartFunctionInvocationError);

public sealed class RunFunctionTimerHandler(
    AuthorizedNames authorizedNames,
    IActorContext actors,
    StartFunctionInvocation startFunctionInvocation,
    TimeProvider timeProvider
) : IMediatorOutcomeHandler<RunFunctionTimerRequest, RunFunctionTimerOutcome>
{
    public async Task<RunFunctionTimerOutcome> HandleAsync(
        RunFunctionTimerRequest request,
        CancellationToken cancellationToken = default)
    {
        // The authorized ID, not the name: the name may belong to another app by now.
        if (authorizedNames.IdOf(request, actors.Current) is not { } functionAppId)
            return new FunctionAppNameNotFound(request.Name);
        // The run belongs to the active revision in any case, so a newer revision is no reason to refuse it.
        if (ResourceETag.ParseIfMatch(request.IfMatch)?.Any(version => version.Id == functionAppId) == false)
            return new FunctionAppVersionChanged(functionAppId);

        var outcome = await startFunctionInvocation(
            request.TenantId,
            functionAppId,
            request.HandlerName,
            request.Body.IdempotencyKey,
            new FunctionInvocationStarter(request.User.UserId, request.User.Email),
            timeProvider.GetUtcNow(),
            cancellationToken);
        return outcome switch
        {
            StartedFunctionInvocation started => new RunFunctionTimerResponse(started.InvocationId),
            StartFunctionInvocationError error => error,
        };
    }
}

public sealed class RunFunctionTimerRequestValidator : AbstractValidator<RunFunctionTimerRequest>
{
    public RunFunctionTimerRequestValidator()
    {
        RuleFor(request => request.Body).NotNull();
        When(
            request => request.Body is not null,
            () => RuleFor(request => request.Body.IdempotencyKey).NotEmpty().MaximumLength(128));
    }
}
