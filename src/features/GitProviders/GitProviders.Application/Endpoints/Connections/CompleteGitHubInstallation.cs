// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitProviders.Application.Common;
using Pole.Features.GitProviders.Application.GitHub;
using Pole.Features.GitProviders.Application.Setup;
using Pole.Mediator;
using static Pole.Features.GitProviders.Application.Common.GitProviderHttpMappings;

namespace Pole.Features.GitProviders.Application.Endpoints.Connections;

[RequiresTenantPermission(GitProvidersPermissions.Manage)]
public sealed record CompleteGitHubInstallationRequest(
    [FromBody] CompleteGitHubInstallationBody Body,
    [FromTenantHeader] string TenantId,
    CurrentUser User
) : IMediatorRequest<CompleteGitHubInstallationOutcome>, ITenantOperation;

public sealed record CompleteGitHubInstallationBody(
    string ConfirmationToken
);

public sealed class CompleteGitHubInstallationValidator : AbstractValidator<CompleteGitHubInstallationRequest>
{
    public CompleteGitHubInstallationValidator()
    {
        RuleFor(request => request.Body.ConfirmationToken)
            .Must(GitHubSetupTokenService.IsToken)
            .WithMessage("The confirmation token is not valid.");
    }
}

public union CompleteGitHubInstallationOutcome(
    CompleteGitHubInstallationResponse,
    GitHubSetupNotFound,
    GitProviderConnectionOwnershipRejected,
    GitProviderConnectionNameConflict,
    GitProviderConnectionNameMismatch);

public sealed class CompleteGitHubInstallationHandler(
    ConfirmGitHubSetup confirmGitHubSetup
) : IMediatorOutcomeHandler<CompleteGitHubInstallationRequest, CompleteGitHubInstallationOutcome>
{
    public async Task<CompleteGitHubInstallationOutcome> HandleAsync(
        CompleteGitHubInstallationRequest request,
        CancellationToken cancellationToken = default)
    {
        var confirmed = await confirmGitHubSetup(
            new ConfirmGitHubSetupRequest(request.TenantId, request.User, request.Body.ConfirmationToken),
            cancellationToken);
        return confirmed switch
        {
            LinkedGitProviderConnection connection => new CompleteGitHubInstallationResponse(connection.Id),
            GitHubSetupNotFound missing => missing,
            GitProviderConnectionOwnershipRejected rejected => rejected,
            GitProviderConnectionNameConflict conflict => conflict,
            GitProviderConnectionNameMismatch mismatch => mismatch,
        };
    }
}

public static class CompleteGitHubInstallationEndpoint
{
    public static IEndpointRouteBuilder MapCompleteGitHubInstallationEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/github/complete",
                async (
                    IMediator mediator, [AsParameters] CompleteGitHubInstallationRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        CompleteGitHubInstallationResponse response => Results.Ok(response),
                        GitHubSetupNotFound missing => MapGitHubSetupNotFound(missing),
                        GitProviderConnectionOwnershipRejected rejected => MapConnectionOwnershipRejected(rejected),
                        GitProviderConnectionNameConflict conflict => MapConnectionNameConflict(conflict),
                        GitProviderConnectionNameMismatch mismatch => MapConnectionNameMismatch(mismatch),
                    });
                })
            .WithName("CompleteGitHubInstallation")
            .WithAuditActions(GitProviderAudit.ConnectionConnected)
            .Produces<CompleteGitHubInstallationResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
        return app;
    }
}
