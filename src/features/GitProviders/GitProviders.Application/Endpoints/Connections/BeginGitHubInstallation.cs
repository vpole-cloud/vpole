// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using MongoDB.Bson;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitProviders.Application.Common;
using Pole.Features.GitProviders.Application.GitHub;
using Pole.Features.GitProviders.Application.Setup;
using Pole.Features.GitProviders.Domain;
using Pole.Mediator;
using Pole.Workloads;
using static Pole.Features.GitProviders.Application.Common.GitProviderHttpMappings;

namespace Pole.Features.GitProviders.Application.Endpoints.Connections;

[RequiresTenantPermission(GitProvidersPermissions.Manage)]
public sealed record BeginGitHubInstallationRequest(
    [FromBody] BeginGitHubInstallationBody Body,
    [FromTenantHeader] string TenantId,
    [FromClaim(Claims.UserId)] ClaimValue CurrentUserId
) : IMediatorRequest<BeginGitHubInstallationOutcome>, ITenantOperation;

public sealed record BeginGitHubInstallationBody(
    string TechnicalName
);

public sealed class BeginGitHubInstallationValidator : AbstractValidator<BeginGitHubInstallationRequest>
{
    public BeginGitHubInstallationValidator()
    {
        RuleFor(request => request.Body.TechnicalName)
            .Must(ResourceTechnicalName.IsValid)
            .WithMessage("Technical name must be a lowercase DNS label beginning with a letter, up to 63 characters.");
    }
}

public union BeginGitHubInstallationOutcome(BeginGitHubInstallationResponse, GitHubIntegrationNotConfigured);

public sealed class BeginGitHubInstallationHandler(
    CreateGitHubSetupAttempt createGitHubSetupAttempt,
    GitHubSetupTokenService tokenService,
    GitHubAppOptions options,
    TimeProvider timeProvider
) : IMediatorOutcomeHandler<BeginGitHubInstallationRequest, BeginGitHubInstallationOutcome>
{
    public async Task<BeginGitHubInstallationOutcome> HandleAsync(
        BeginGitHubInstallationRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!options.IsConfigured)
            return new GitHubIntegrationNotConfigured();

        var state = tokenService.CreateState();
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var attempt = GitHubSetupAttemptFactory.Create(
            request.TenantId,
            request.CurrentUserId.Value,
            request.Body.TechnicalName,
            tokenService.Hash(state),
            new GitHubSetupAttemptFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), now, now.AddMinutes(10)));
        await createGitHubSetupAttempt(attempt, cancellationToken);

        var installUrl = QueryHelpers.AddQueryString(
            $"{options.WebBaseUrl.TrimEnd('/')}/apps/{Uri.EscapeDataString(options.AppSlug)}/installations/new",
            "state",
            state);
        return new BeginGitHubInstallationResponse(installUrl, attempt.ExpiresAtUtc);
    }
}

public static class BeginGitHubInstallationEndpoint
{
    public static IEndpointRouteBuilder MapBeginGitHubInstallationEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/github/install",
                async (
                    IMediator mediator, [AsParameters] BeginGitHubInstallationRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        BeginGitHubInstallationResponse response => Results.Ok(response),
                        GitHubIntegrationNotConfigured error => MapGitHubIntegrationNotConfigured(error),
                    });
                })
            .WithName("BeginGitHubInstallation")
            .WithoutAudit("A setup attempt changes no connection; the completed connection is recorded.")
            .Produces<BeginGitHubInstallationResponse>()
            .ProducesProblem(StatusCodes.Status409Conflict);
        return app;
    }
}
