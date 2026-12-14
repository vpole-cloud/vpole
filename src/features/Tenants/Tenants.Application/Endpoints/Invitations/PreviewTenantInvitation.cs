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

public sealed record PreviewTenantInvitationRequest(
    [FromBody] InvitationTokenBody Body
) : IMediatorRequest<PreviewTenantInvitationOutcome>, IPublicOperation;

public union PreviewTenantInvitationOutcome(InvitationPreviewDto, InvitationUnavailable);

public sealed class PreviewTenantInvitationValidator : AbstractValidator<PreviewTenantInvitationRequest>
{
    public PreviewTenantInvitationValidator() => RuleFor(request => request.Body.Token).InvitationToken();
}

public sealed class PreviewTenantInvitationHandler(
    MongoLoadInvitation load
) : IMediatorOutcomeHandler<PreviewTenantInvitationRequest, PreviewTenantInvitationOutcome>
{
    public async Task<PreviewTenantInvitationOutcome> HandleAsync(
        PreviewTenantInvitationRequest request,
        CancellationToken cancellationToken = default)
    {
        var preview = await load.PreviewAsync(request.Body.Token, cancellationToken);
        return preview is null ? new InvitationUnavailable() : preview;
    }
}

public static class PreviewTenantInvitationEndpoint
{
    public static IEndpointRouteBuilder MapPreviewTenantInvitationEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/tenant-invitations/preview",
                async (
                    [AsParameters] PreviewTenantInvitationRequest request, IMediator mediator,
                    CancellationToken ct) =>
                {
                    var result = await mediator.Send(request, ct);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        InvitationPreviewDto preview => Results.Ok(preview),
                        InvitationUnavailable error => InvitationHttpProblems.Unavailable(error),
                    });
                })
            .WithoutTenantContext()
            .AllowAnonymous()
            .WithName("PreviewTenantInvitation")
            .WithoutAudit("Reading an invitation by its link changes nothing.")
            .Produces<InvitationPreviewDto>();
        return app;
    }
}
