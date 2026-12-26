// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using Pole.Features.GitProviders.Application.Common;
using Pole.Features.GitProviders.Application.Setup;
using Pole.Features.GitProviders.Domain;

namespace Pole.Features.GitProviders.Application.GitHub;

/// <summary>
///     Handles the browser's returns from GitHub. They come without a Pole session, so they only prepare the list of
///     installations. The user who started the setup connects one of them with their own session.
/// </summary>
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
    /// <summary>Leads from a new installation into the authorization that every setup goes through.</summary>
    public async Task<string> HandleInstallationCallbackAsync(
        string? installationId,
        string? state,
        string? setupAction,
        CancellationToken cancellationToken = default)
    {
        if (!options.IsConfigured)
            return ErrorRedirect("not-configured");
        if (!long.TryParse(installationId, NumberStyles.None, CultureInfo.InvariantCulture, out _) ||
            string.IsNullOrWhiteSpace(state))
            return ErrorRedirect("invalid-installation-callback");
        if (!string.IsNullOrWhiteSpace(setupAction) && setupAction is not ("install" or "update"))
            return ErrorRedirect("unsupported-setup-action");

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var attempt = await setupPersistence.FindAwaitingInstallationAsync(
            tokenService.Hash(state),
            now,
            cancellationToken);
        if (attempt is null)
            return ErrorRedirect("expired-or-invalid-state");

        var request = authorizationRequests.Create();
        var authorization = new AwaitingGitHubAuthorization(
            request.StateHash,
            request.ProtectedCodeVerifier,
            installationId);
        var updated = await setupPersistence.PromoteToAuthorizationAsync(attempt.Id, authorization, cancellationToken);
        return updated is null ? ErrorRedirect("expired-or-invalid-state") : request.Url;
    }

    public async Task<string> HandleOAuthCallbackAsync(
        string? code,
        string? state,
        CancellationToken cancellationToken = default)
    {
        if (!options.IsConfigured)
            return ErrorRedirect("not-configured");
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(state))
            return ErrorRedirect("invalid-oauth-callback");

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var attempt = await setupPersistence.ConsumeAuthorizationAsync(
            tokenService.Hash(state),
            now,
            cancellationToken);
        return attempt?.State is AwaitingGitHubAuthorization authorization
            ? await OfferInstallationsAsync(attempt, authorization, code, cancellationToken)
            : ErrorRedirect("expired-or-invalid-state");
    }

    /// <summary>
    ///     Checks every installation that the user can see while their token is at hand, and then drops the token. The
    ///     setup token goes only to the browser that authorized the app, so the user who started the setup cannot read
    ///     the installations of somebody else who followed their link.
    /// </summary>
    private async Task<string> OfferInstallationsAsync(
        GitHubSetupAttempt attempt,
        AwaitingGitHubAuthorization authorization,
        string code,
        CancellationToken cancellationToken)
    {
        try
        {
            var verifier = authorizationRequests.ReadCodeVerifier(authorization.ProtectedCodeVerifier);
            var userAccessToken = await gitHubClient.ExchangeOAuthCodeAsync(code, verifier, cancellationToken);
            var installations = await installationChecks.CheckAllAsync(userAccessToken, cancellationToken);
            var setupToken = tokenService.CreateState();
            var choice = new AwaitingGitHubInstallationChoice(
                tokenService.Hash(setupToken),
                installations.Items,
                installations.HasMore);
            if (await setupPersistence.AwaitChoiceAsync(attempt.Id, choice, cancellationToken) is null)
                return ErrorRedirect("expired-or-invalid-state");

            var isListed = installations.Items.Exists(item =>
                item.Installation.ExternalInstallationId == authorization.InstalledId);
            return ChoiceRedirect(attempt.TenantId, setupToken, isListed ? authorization.InstalledId : null);
        }
        catch (Exception exception) when (exception is CryptographicException ||
                                          exception.IsGitHubFailure(cancellationToken))
        {
            return ErrorRedirect("oauth-verification-failed");
        }
    }

    // Browsers do not send the fragment to a server, so the token stays out of access logs and referrers.
    private string ChoiceRedirect(
        string tenantId,
        string setupToken,
        string? installedId) => ConsoleUrl("choose", "tenant", tenantId) + "#github-setup=" + setupToken +
        (installedId is null ? "" : "&installation=" + installedId);

    private string ErrorRedirect(string reason) => ConsoleUrl("error", "reason", reason);

    private string ConsoleUrl(
        string status,
        string key,
        string value) => QueryHelpers.AddQueryString(
        options.FrontendBaseUrl.TrimEnd('/') + "/integrations/connect",
        new Dictionary<string, string?>
        {
            ["github"] = status,
            [key] = value,
        });
}
