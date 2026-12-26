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
using Pole.Features.GitProviders.Contracts;
using Pole.Mediator;
using Pole.Workloads;
using static Pole.Features.GitProviders.Application.Common.GitProviderHttpMappings;

namespace Pole.Features.GitProviders.Application.Endpoints.Connections;

[RequiresTenantPermission(GitProvidersPermissions.Manage)]
public sealed record ConnectGitHubInstallationRequest(
    [FromBody] ConnectGitHubInstallationBody Body,
    [FromTenantHeader] string TenantId,
    CurrentUser User
) : IMediatorRequest<ConnectGitHubInstallationOutcome>, ITenantOperation;

public sealed record ConnectGitHubInstallationBody(
    string SetupToken,
    string InstallationId,
    string TechnicalName
);

public sealed class ConnectGitHubInstallationValidator : AbstractValidator<ConnectGitHubInstallationRequest>
{
    public ConnectGitHubInstallationValidator()
    {
        RuleFor(request => request.Body.SetupToken)
            .Must(GitHubSetupTokenService.IsToken)
            .WithMessage("The setup token is not valid.");
        RuleFor(request => request.Body.InstallationId).NotEmpty();
        RuleFor(request => request.Body.TechnicalName)
            .Must(ResourceTechnicalName.IsValid)
            .WithMessage("Technical name must be a lowercase DNS label beginning with a letter, up to 63 characters.");
    }
}

public union ConnectGitHubInstallationOutcome(
    CompleteGitHubInstallationResponse,
    GitHubSetupNotFound,
    GitHubInstallationNotAvailable,
    GitHubInstallationChanged,
    GitProviderUnavailable,
    GitProviderConnectionOwnershipRejected,
    GitProviderConnectionNameConflict,
    GitProviderConnectionNameMismatch);

public sealed class ConnectGitHubInstallationHandler(
    ConnectCheckedGitHubInstallation connectCheckedGitHubInstallation
) : IMediatorOutcomeHandler<ConnectGitHubInstallationRequest, ConnectGitHubInstallationOutcome>
{
    public async Task<ConnectGitHubInstallationOutcome> HandleAsync(
        ConnectGitHubInstallationRequest request,
        CancellationToken cancellationToken = default)
    {
        var connected = await connectCheckedGitHubInstallation(
            new GitHubInstallationChoice(
                request.TenantId,
                request.User,
                request.Body.SetupToken,
                request.Body.InstallationId,
                request.Body.TechnicalName),
            cancellationToken);
        return connected switch
        {
            LinkedGitProviderConnection connection => new CompleteGitHubInstallationResponse(connection.Id),
            GitHubSetupNotFound missing => missing,
            GitHubInstallationNotAvailable refused => refused,
            GitHubInstallationChanged changed => changed,
            GitProviderUnavailable unavailable => unavailable,
            GitProviderConnectionOwnershipRejected rejected => rejected,
            GitProviderConnectionNameConflict conflict => conflict,
            GitProviderConnectionNameMismatch mismatch => mismatch,
        };
    }
}

public static class ConnectGitHubInstallationEndpoint
{
    public static IEndpointRouteBuilder MapConnectGitHubInstallationEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/github/connect",
                async (
                    IMediator mediator, [AsParameters] ConnectGitHubInstallationRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        CompleteGitHubInstallationResponse response => Results.Ok(response),
                        GitHubSetupNotFound missing => MapGitHubSetupNotFound(missing),
                        GitHubInstallationNotAvailable refused => MapGitHubInstallationNotAvailable(refused),
                        GitHubInstallationChanged changed => MapGitHubInstallationChanged(changed),
                        GitProviderUnavailable unavailable => MapProviderUnavailable(unavailable),
                        GitProviderConnectionOwnershipRejected rejected => MapConnectionOwnershipRejected(rejected),
                        GitProviderConnectionNameConflict conflict => MapConnectionNameConflict(conflict),
                        GitProviderConnectionNameMismatch mismatch => MapConnectionNameMismatch(mismatch),
                    });
                })
            .WithName("ConnectGitHubInstallation")
            .WithAuditActions(GitProviderAudit.ConnectionConnected)
            .Produces<CompleteGitHubInstallationResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status502BadGateway);
        return app;
    }
}
