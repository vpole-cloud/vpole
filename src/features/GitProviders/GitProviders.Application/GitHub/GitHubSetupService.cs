// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using Pole.Features.GitProviders.Application.Common;
using Pole.Features.GitProviders.Application.Setup;
using Pole.Features.GitProviders.Domain;

namespace Pole.Features.GitProviders.Application.GitHub;

internal sealed class GitHubSetupService(
    GitHubSetupPersistence setupPersistence,
    IGitHubAppClient gitHubClient,
    GitHubInstallationChecks installationChecks,
    GitHubAuthorizationRequests authorizationRequests,
    GitHubSetupTokenService tokenService,
    GitHubAppOptions options,
    TimeProvider timeProvider
)
{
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
        if (attempt?.State is not AwaitingGitHubInstallation awaiting)
            return FrontendRedirect("error", "expired-or-invalid-state");

        try
        {
            var installation = await gitHubClient.GetInstallationAsync(installationId, cancellationToken);
            if (!installation.CanReadContents())
                return FrontendRedirect("error", "contents-permission-required");

            var authorization = authorizationRequests.Create();
            var oauthSetup = new AwaitingGitHubOAuth(
                authorization.StateHash,
                authorization.ProtectedCodeVerifier,
                awaiting.TechnicalName,
                installation.ToMetadata());
            var updated = await setupPersistence.PromoteToOAuthAsync(attempt.Id, oauthSetup, cancellationToken);
            return updated is null ? FrontendRedirect("error", "setup-already-used") : authorization.Url;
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
        return attempt?.State switch
        {
            AwaitingGitHubOAuth setup => await VerifyInstallationAsync(attempt.Id, setup, code, cancellationToken),
            AwaitingGitHubAuthorization setup => await OfferInstallationsAsync(attempt, setup, code, cancellationToken),
            _ => FrontendRedirect("error", "expired-or-invalid-state"),
        };
    }

    private async Task<string> VerifyInstallationAsync(
        string attemptId,
        AwaitingGitHubOAuth oauthSetup,
        string code,
        CancellationToken cancellationToken)
    {
        try
        {
            var verifier = authorizationRequests.ReadCodeVerifier(oauthSetup.ProtectedCodeVerifier);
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
                oauthSetup.TechnicalName,
                oauthSetup.Installation);
            var awaiting = await setupPersistence.AwaitUserAsync(attemptId, confirmation, cancellationToken);
            return awaiting is null
                ? FrontendRedirect("error", "expired-or-invalid-state")
                : ConfirmationRedirect(awaiting.TenantId, confirmationToken);
        }
        catch (Exception exception) when (exception is GitHubApiException or CryptographicException)
        {
            return FrontendRedirect("error", "oauth-verification-failed");
        }
    }

    /// <summary>
    ///     Checks every installation that the user can see while their token is at hand, and then drops the token. The
    ///     setup token goes only to the browser that authorized the app, so the user who started the setup cannot read
    ///     the installations of somebody else who followed their link.
    /// </summary>
    private async Task<string> OfferInstallationsAsync(
        GitHubSetupAttempt attempt,
        AwaitingGitHubAuthorization setup,
        string code,
        CancellationToken cancellationToken)
    {
        try
        {
            var verifier = authorizationRequests.ReadCodeVerifier(setup.ProtectedCodeVerifier);
            var userAccessToken = await gitHubClient.ExchangeOAuthCodeAsync(code, verifier, cancellationToken);
            var installations = await installationChecks.CheckAllAsync(userAccessToken, cancellationToken);
            var setupToken = tokenService.CreateState();
            var choice = new AwaitingGitHubInstallationChoice(
                tokenService.Hash(setupToken),
                installations.Items,
                installations.HasMore);
            return await setupPersistence.AwaitUserAsync(attempt.Id, choice, cancellationToken) is null
                ? ChoiceRedirect("error", "reason", "expired-or-invalid-state")
                : ChoiceRedirect("choose", "tenant", attempt.TenantId) + "#github-setup=" + setupToken;
        }
        catch (Exception exception) when (exception is CryptographicException ||
                                          exception.IsGitHubFailure(cancellationToken))
        {
            return ChoiceRedirect("error", "reason", "oauth-verification-failed");
        }
    }

    // Browsers do not send the fragment to a server, so the token stays out of access logs and referrers.
    private string ConfirmationRedirect(string tenantId, string confirmationToken) =>
        FrontendRedirect("confirm", "tenant", tenantId) + "#github-confirmation=" + confirmationToken;

    private string FrontendRedirect(string status, string reason) => FrontendRedirect(status, "reason", reason);

    private string FrontendRedirect(
        string status,
        string key,
        string value) => ConsoleUrl("/integrations", status, key, value);

    private string ChoiceRedirect(
        string status,
        string key,
        string value) => ConsoleUrl("/integrations/connect", status, key, value);

    private string ConsoleUrl(
        string path,
        string status,
        string key,
        string value) => QueryHelpers.AddQueryString(
        options.FrontendBaseUrl.TrimEnd('/') + path,
        new Dictionary<string, string?>
        {
            ["github"] = status,
            [key] = value,
        });
}
