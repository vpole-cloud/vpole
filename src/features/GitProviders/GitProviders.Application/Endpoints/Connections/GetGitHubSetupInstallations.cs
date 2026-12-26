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
public sealed record GetGitHubSetupInstallationsRequest(
    [FromBody] GetGitHubSetupInstallationsBody Body,
    [FromTenantHeader] string TenantId,
    [FromClaim(Claims.UserId)] ClaimValue CurrentUserId
) : IMediatorRequest<GetGitHubSetupInstallationsOutcome>, ITenantOperation;

public sealed record GetGitHubSetupInstallationsBody(
    string SetupToken
);

public sealed class GetGitHubSetupInstallationsValidator : AbstractValidator<GetGitHubSetupInstallationsRequest>
{
    public GetGitHubSetupInstallationsValidator()
    {
        RuleFor(request => request.Body.SetupToken)
            .Must(GitHubSetupTokenService.IsToken)
            .WithMessage("The setup token is not valid.");
    }
}

public union GetGitHubSetupInstallationsOutcome(GitHubSetupInstallationsDto, GitHubSetupNotFound);

public sealed class GetGitHubSetupInstallationsHandler(
    LoadGitHubSetupInstallations loadGitHubSetupInstallations
) : IMediatorOutcomeHandler<GetGitHubSetupInstallationsRequest, GetGitHubSetupInstallationsOutcome>
{
    public async Task<GetGitHubSetupInstallationsOutcome> HandleAsync(
        GetGitHubSetupInstallationsRequest request,
        CancellationToken cancellationToken = default)
    {
        var loaded = await loadGitHubSetupInstallations(
            new GitHubSetupReference(request.TenantId, request.CurrentUserId.Value, request.Body.SetupToken),
            cancellationToken);
        return loaded switch
        {
            GitHubSetupInstallationsDto installations => installations,
            GitHubSetupNotFound missing => missing,
        };
    }
}

public static class GetGitHubSetupInstallationsEndpoint
{
    public static IEndpointRouteBuilder MapGetGitHubSetupInstallationsEndpoint(this IEndpointRouteBuilder app)
    {
        // A read, but a POST, because the setup token must stay out of addresses and access logs.
        app.MapPost(
                "/github/installations",
                async (
                    IMediator mediator, [AsParameters] GetGitHubSetupInstallationsRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        GitHubSetupInstallationsDto installations => Results.Ok(installations),
                        GitHubSetupNotFound missing => MapGitHubSetupNotFound(missing),
                    });
                })
            .WithName("GetGitHubSetupInstallations")
            .WithoutAudit("Reading the checked installations changes nothing.")
            .Produces<GitHubSetupInstallationsDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);
        return app;
    }
}
