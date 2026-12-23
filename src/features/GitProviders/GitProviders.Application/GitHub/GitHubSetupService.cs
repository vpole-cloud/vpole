// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Pole.Features.GitProviders.Application.Common;
using Pole.Features.GitProviders.Application.Setup;
using Pole.Features.GitProviders.Domain;

namespace Pole.Features.GitProviders.Application.GitHub;

internal sealed class GitHubSetupService(
    GitHubSetupPersistence setupPersistence,
    IGitHubAppClient gitHubClient,
    GitHubSetupTokenService tokenService,
    IDataProtectionProvider dataProtectionProvider,
    GitHubAppOptions options,
    TimeProvider timeProvider
)
{
    private readonly IDataProtector _protector
        = dataProtectionProvider.CreateProtector("Pole.GitHubApp.PkceVerifier.v1");

    public async Task<string> HandleInstallationCallbackAsync(
        string? installationId,
        string? state,
        string? setupAction,
        CancellationToken cancellationToken = default)
    {
        if (!options.IsConfigured)
            return FrontendRedirect("error", "not-configured");
        if (string.IsNullOrWhiteSpace(installationId) || string.IsNullOrWhiteSpace(state))
            return FrontendRedirect("error", "invalid-installation-callback");
        if (!string.IsNullOrWhiteSpace(setupAction) && setupAction is not ("install" or "update"))
            return FrontendRedirect("error", "unsupported-setup-action");

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var attempt = await setupPersistence.FindAwaitingInstallationAsync(
            tokenService.Hash(state),
            now,
            cancellationToken);
        if (attempt is null)
            return FrontendRedirect("error", "expired-or-invalid-state");

        try
        {
            var installation = await gitHubClient.GetInstallationAsync(installationId, cancellationToken);
            if (!HasContentsReadPermission(installation))
                return FrontendRedirect("error", "contents-permission-required");

            var oauthState = tokenService.CreateState();
            var verifier = tokenService.CreateCodeVerifier();
            var oauthSetup = new AwaitingGitHubOAuth(
                tokenService.Hash(oauthState),
                _protector.Protect(verifier),
                new GitHubInstallationMetadata(
                    installation.Id,
                    installation.AccountId,
                    installation.AccountLogin,
                    ParseAccountType(installation.AccountType),
                    ParseRepositorySelection(installation.RepositorySelection)));
            var updated = await setupPersistence.PromoteToOAuthAsync(attempt.Id, oauthSetup, cancellationToken);
            if (updated is null)
                return FrontendRedirect("error", "setup-already-used");

            var challenge = tokenService.CreateCodeChallenge(verifier);
            var query = new Dictionary<string, string?>
            {
                ["client_id"] = options.ClientId,
                ["redirect_uri"] = options.OAuthCallbackUrl,
                ["state"] = oauthState,
                ["code_challenge"] = challenge,
                ["code_challenge_method"] = "S256",
            };
            return QueryHelpers.AddQueryString($"{options.WebBaseUrl.TrimEnd('/')}/login/oauth/authorize", query);
        }
        catch (GitHubApiException)
        {
            return FrontendRedirect("error", "github-installation-unavailable");
        }
    }

    public async Task<string> HandleOAuthCallbackAsync(
        string? code,
        string? state,
        CancellationToken cancellationToken = default)
    {
        if (!options.IsConfigured)
            return FrontendRedirect("error", "not-configured");
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(state))
            return FrontendRedirect("error", "invalid-oauth-callback");

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var attempt = await setupPersistence.ConsumeOAuthAsync(tokenService.Hash(state), now, cancellationToken);
        if (attempt?.State is not AwaitingGitHubOAuth oauthSetup)
            return FrontendRedirect("error", "expired-or-invalid-state");

        try
        {
            var verifier = _protector.Unprotect(oauthSetup.ProtectedCodeVerifier);
            var userAccessToken = await gitHubClient.ExchangeOAuthCodeAsync(code, verifier, cancellationToken);
            var access = await gitHubClient.GetUserInstallationAccessAsync(
                userAccessToken,
                oauthSetup.Installation.ExternalInstallationId,
                cancellationToken);
            if (access is GitHubInstallationAccess.None)
                return FrontendRedirect("error", "installation-access-denied");
            // The connection reads every repository of the installation, so its creator must be able to as well.
            if (access is GitHubInstallationAccess.SomeRepositories)
                return FrontendRedirect("error", "installation-access-incomplete");

            // Whoever followed the GitHub links is not necessarily the user who started the setup, so the
            // console confirms it with that user's session before anything is linked.
            var confirmationToken = tokenService.CreateState();
            var confirmation = new AwaitingGitHubConfirmation(
                tokenService.Hash(confirmationToken),
                oauthSetup.Installation);
            var awaiting = await setupPersistence.AwaitConfirmationAsync(attempt.Id, confirmation, cancellationToken);
            return awaiting is null
                ? FrontendRedirect("error", "expired-or-invalid-state")
                : ConfirmationRedirect(awaiting.TenantId, confirmationToken);
        }
        catch (Exception exception) when (exception is GitHubApiException or CryptographicException)
        {
            return FrontendRedirect("error", "oauth-verification-failed");
        }
    }

    // Browsers do not send the fragment to a server, so the token stays out of access logs and referrers.
    private string ConfirmationRedirect(string tenantId, string confirmationToken) =>
        FrontendRedirect("confirm", "tenant", tenantId) + "#github-confirmation=" + confirmationToken;

    private string FrontendRedirect(string status, string reason) => FrontendRedirect(status, "reason", reason);

    private string FrontendRedirect(string status, string key, string value) => QueryHelpers.AddQueryString(
        options.FrontendBaseUrl.TrimEnd('/') + "/",
        new Dictionary<string, string?>
        {
            ["view"] = "integrations",
            ["github"] = status,
            [key] = value,
        });

    private static bool HasContentsReadPermission(GitHubInstallation installation) =>
        installation.Permissions.TryGetValue("contents", out var permission) && permission is "read" or "write";

    private static GitProviderAccountType ParseAccountType(string value) =>
        value.Equals("Organization", StringComparison.OrdinalIgnoreCase)
            ? GitProviderAccountType.Organization
            : GitProviderAccountType.User;

    private static GitProviderRepositorySelection ParseRepositorySelection(string value) =>
        value.Equals("all", StringComparison.OrdinalIgnoreCase)
            ? GitProviderRepositorySelection.All
            : GitProviderRepositorySelection.Selected;
}
