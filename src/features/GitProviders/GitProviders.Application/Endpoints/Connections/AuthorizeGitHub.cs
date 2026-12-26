// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Pole.ASP.Helpers;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitProviders.Application.Common;
using Pole.Features.GitProviders.Application.Setup;
using Pole.Mediator;
using static Pole.Features.GitProviders.Application.Common.GitProviderHttpMappings;

namespace Pole.Features.GitProviders.Application.Endpoints.Connections;

[RequiresTenantPermission(GitProvidersPermissions.Manage)]
public sealed record AuthorizeGitHubRequest(
    [FromTenantHeader] string TenantId,
    [FromClaim(Claims.UserId)] ClaimValue CurrentUserId
) : IMediatorRequest<AuthorizeGitHubOutcome>, ITenantOperation;

public union AuthorizeGitHubOutcome(AuthorizeGitHubResponse, GitHubIntegrationNotConfigured);

public sealed class AuthorizeGitHubHandler(
    StartGitHubAuthorization startGitHubAuthorization,
    GitHubAppOptions options
) : IMediatorOutcomeHandler<AuthorizeGitHubRequest, AuthorizeGitHubOutcome>
{
    public async Task<AuthorizeGitHubOutcome> HandleAsync(
        AuthorizeGitHubRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!options.IsConfigured)
            return new GitHubIntegrationNotConfigured();

        var started = await startGitHubAuthorization(request.TenantId, request.CurrentUserId.Value, cancellationToken);
        return new AuthorizeGitHubResponse(started.AuthorizeUrl, started.ExpiresAtUtc);
    }
}

public static class AuthorizeGitHubEndpoint
{
    public static IEndpointRouteBuilder MapAuthorizeGitHubEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/github/authorize",
                async (
                    IMediator mediator, [AsParameters] AuthorizeGitHubRequest request,
                    CancellationToken cancellationToken) =>
                {
                    var result = await mediator.Send(request, cancellationToken);
                    return result.ToHttpResult(outcome => outcome switch
                    {
                        AuthorizeGitHubResponse response => Results.Ok(response),
                        GitHubIntegrationNotConfigured error => MapGitHubIntegrationNotConfigured(error),
                    });
                })
            .WithName("AuthorizeGitHub")
            .WithoutAudit("A setup attempt changes no connection; the completed connection is recorded.")
            .Produces<AuthorizeGitHubResponse>()
            .ProducesProblem(StatusCodes.Status409Conflict);
        return app;
    }
}
