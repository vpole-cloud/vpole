// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Pole.Features.GitProviders.Application.Common;

namespace Pole.Features.GitProviders.Application.GitHub;

internal sealed record GitHubAuthorizationRequest(
    string Url,
    string StateHash,
    string ProtectedCodeVerifier
);

/// <summary>Builds the GitHub address where a user authorizes the app, with a one-time state and PKCE.</summary>
internal sealed class GitHubAuthorizationRequests(
    GitHubSetupTokenService tokenService,
    IDataProtectionProvider dataProtectionProvider,
    GitHubAppOptions options
)
{
    private readonly IDataProtector _protector
        = dataProtectionProvider.CreateProtector("Pole.GitHubApp.PkceVerifier.v1");

    internal GitHubAuthorizationRequest Create()
    {
        var state = tokenService.CreateState();
        var verifier = tokenService.CreateCodeVerifier();
        var url = QueryHelpers.AddQueryString(
            $"{options.WebBaseUrl.TrimEnd('/')}/login/oauth/authorize",
            new Dictionary<string, string?>
            {
                ["client_id"] = options.ClientId,
                ["redirect_uri"] = options.OAuthCallbackUrl,
                ["state"] = state,
                ["code_challenge"] = tokenService.CreateCodeChallenge(verifier),
                ["code_challenge_method"] = "S256",
            });
        return new GitHubAuthorizationRequest(url, tokenService.Hash(state), _protector.Protect(verifier));
    }

    internal string ReadCodeVerifier(string protectedCodeVerifier) => _protector.Unprotect(protectedCodeVerifier);
}
