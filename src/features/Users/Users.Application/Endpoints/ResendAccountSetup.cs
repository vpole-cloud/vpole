// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Users.Application.AccountSetup;
using Pole.Features.Users.Application.Auditing;
using Pole.Mediator;
using static Pole.Features.Users.Application.UserHttpProblemMappings;

namespace Pole.Features.Users.Application.Endpoints;

public static class ResendAccountSetup
{
    public static IEndpointRouteBuilder MapResendAccountSetupEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/{UserId}/setup-email",
                async (
                    IMediator mediator, [AsParameters] ResendAccountSetupRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        AccountSetupRequested => Results.Accepted(),
                        AccountSetupUserNotFound error => MapAccountSetupUserNotFound(error),
                    });
                })
            .WithName("ResendAccountSetup")
            .WithAuditActions(UserAudit.AccountSetupRequested)
            .RequireAuthorization(Policy.Admin)
            .Produces(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return app;
    }
}

public sealed record ResendAccountSetupRequest(
    [FromRoute] string UserId,
    CurrentUser User
) : IMediatorRequest<ResendAccountSetupOutcome>, IPlatformOperation;

public union ResendAccountSetupOutcome(AccountSetupRequested, AccountSetupUserNotFound);

public sealed class ResendAccountSetupHandler(
    RequestAccountSetup requestAccountSetup
) : IMediatorOutcomeHandler<ResendAccountSetupRequest, ResendAccountSetupOutcome>
{
    public async Task<ResendAccountSetupOutcome> HandleAsync(
        ResendAccountSetupRequest request,
        CancellationToken cancellationToken = default) => await requestAccountSetup(
            request.UserId,
            UserAudit.User(request.User),
            cancellationToken) switch
        {
            AccountSetupRequested requested => requested,
            AccountSetupUserNotFound notFound => notFound,
        };
}

public sealed class ResendAccountSetupValidator : AbstractValidator<ResendAccountSetupRequest>
{
    public ResendAccountSetupValidator() => RuleFor(request => request.UserId).NotEmpty().MaximumLength(128);
}
