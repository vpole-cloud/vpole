// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Pole.Features.GitProviders.Application.Endpoints.Callbacks;
using Pole.Features.GitProviders.Application.Endpoints.Connections;
using Pole.Features.GitProviders.Application.Endpoints.Repositories;
using Pole.Features.GitProviders.Application.Endpoints.SourceRepositories;

namespace Pole.Features.GitProviders.Application.Common;

public static class GitProviderEndpoints
{
    extension(IEndpointRouteBuilder app)
    {
        public IEndpointRouteBuilder MapGitProviderEndpoints()
        {
            app.MapGroup("/git-provider-connections")
                .WithTags("GitProviderConnections")
                .MapGetGitProviderConnectionsEndpoint()
                .MapBeginGitHubInstallationEndpoint()
                .MapCompleteGitHubInstallationEndpoint()
                .MapAuthorizeGitHubEndpoint()
                .MapGetGitHubSetupInstallationsEndpoint()
                .MapConnectGitHubInstallationEndpoint()
                .MapDeleteGitProviderConnectionEndpoint()
                .MapGetProviderRepositoriesEndpoint()
                .MapGetProviderBranchesEndpoint()
                .MapAnalyzeProviderRepositoryEndpoint()
                .MapLinkProviderRepositoryEndpoint();

            app.MapGroup("/source-repositories")
                .WithTags("SourceRepositories")
                .MapGetSourceRepositoriesEndpoint()
                .MapReanalyzeSourceRepositoryEndpoint()
                .MapDeleteSourceRepositoryEndpoint();

            return app;
        }

        public IEndpointRouteBuilder MapGitHubCallbackEndpoints()
        {
            CompleteGitHubInstallationSetup.MapEndpoint(app);
            CompleteGitHubOAuthVerification.MapEndpoint(app);
            ReceiveGitHubWebhook.MapEndpoint(app);
            return app;
        }
    }
}
