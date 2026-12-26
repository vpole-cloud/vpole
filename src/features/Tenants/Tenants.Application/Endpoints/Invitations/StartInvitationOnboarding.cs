// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Tenants.Application.Common;
using Pole.Features.Tenants.Application.Invitations;
using Pole.Mediator;

namespace Pole.Features.Tenants.Application.Endpoints.Invitations;

public sealed record StartInvitationOnboardingRequest(
    [FromBody] InvitationTokenBody Body
) : IMediatorRequest<StartInvitationOnboardingOutcome>, IPublicOperation;

public union StartInvitationOnboardingOutcome(
    InvitationOnboardingDto,
    InvitationUnavailable,
    InvitationIdentitySetupUnavailable);

public sealed class StartInvitationOnboardingValidator : AbstractValidator<StartInvitationOnboardingRequest>
{
    public StartInvitationOnboardingValidator() => RuleFor(request => request.Body.Token).InvitationToken();
}

public sealed class StartInvitationOnboardingHandler(
    StartInvitationOnboarding onboarding
) : IMediatorOutcomeHandler<StartInvitationOnboardingRequest, StartInvitationOnboardingOutcome>
{
    public Task<StartInvitationOnboardingOutcome> HandleAsync(
        StartInvitationOnboardingRequest request,
        CancellationToken cancellationToken = default) => onboarding.InvokeAsync(request.Body.Token, cancellationToken);
}

public static class StartInvitationOnboardingEndpoint
{
    public static IEndpointRouteBuilder MapStartInvitationOnboardingEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/tenant-invitations/onboarding",
                async (
                    [AsParameters] StartInvitationOnboardingRequest request, IMediator mediator,
                    CancellationToken ct) =>
                {
                    var result = await mediator.Send(request, ct);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        InvitationOnboardingDto setup => Results.Ok(setup),
                        InvitationUnavailable error => InvitationHttpProblems.Unavailable(error),
                        InvitationIdentitySetupUnavailable error => InvitationHttpProblems.IdentitySetupUnavailable(
                            error),
                    });
                })
            .WithoutTenantContext()
            .AllowAnonymous()
            .WithName("StartInvitationOnboarding")
            .WithoutAudit(
                "Onboarding only prepares the invited identity and binds it to the invitation; acceptance is recorded.")
            .Produces<InvitationOnboardingDto>();
        return app;
    }
}
