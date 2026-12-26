// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.ASP.Helpers;
using Pole.Features.GitProviders.Application.Common;
using Pole.Features.GitProviders.Application.GitHub;
using Pole.Features.GitProviders.Contracts;
using Pole.Features.GitProviders.Domain;

namespace Pole.Features.GitProviders.Application.Setup;

/// <summary>
///     Connects one of the installations that a setup checked. The setup is spent only together with a saved
///     connection, so after any refusal the user can choose again.
/// </summary>
public delegate Task<ConnectCheckedGitHubInstallationOutcome> ConnectCheckedGitHubInstallation(
    GitHubInstallationChoice choice,
    CancellationToken cancellationToken = default);

public sealed record GitHubInstallationChoice(
    string TenantId,
    CurrentUser User,
    string SetupToken,
    string InstallationId,
    string TechnicalName
);

public union ConnectCheckedGitHubInstallationOutcome(
    LinkedGitProviderConnection,
    GitHubSetupNotFound,
    GitHubInstallationNotAvailable,
    GitHubInstallationChanged,
    GitProviderUnavailable,
    GitProviderConnectionOwnershipRejected,
    GitProviderConnectionNameConflict,
    GitProviderConnectionNameMismatch);

internal sealed class CheckedGitHubInstallationConnector(
    GitHubSetupPersistence persistence,
    GitHubInstallationChecks checks,
    GitHubSetupTokenService tokenService,
    TimeProvider timeProvider
)
{
    public async Task<ConnectCheckedGitHubInstallationOutcome> InvokeAsync(
        GitHubInstallationChoice choice,
        CancellationToken cancellationToken = default)
    {
        var setup = new GitHubSetupReference(choice.TenantId, choice.User.UserId, choice.SetupToken);
        var tokenHash = tokenService.Hash(choice.SetupToken);
        var offered = await persistence.FindChoiceAsync(setup, tokenHash, Now(), cancellationToken);
        if (offered is null)
            return new GitHubSetupNotFound();

        // The browser only names an installation. What may be connected is what the server itself has checked.
        var chosen = offered.Installations.SingleOrDefault(item => string.Equals(
            item.Installation.ExternalInstallationId,
            choice.InstallationId,
            StringComparison.Ordinal));
        if (chosen is not { Status: GitHubInstallationStatus.Available })
            return new GitHubInstallationNotAvailable();

        return await checks.RecheckAsync(chosen, cancellationToken) switch
        {
            GitHubInstallationMetadata current => await ConnectAsync(current),
            GitHubInstallationChanged changed => changed,
            GitProviderUnavailable unavailable => unavailable,
        };

        async Task<ConnectCheckedGitHubInstallationOutcome> ConnectAsync(GitHubInstallationMetadata installation)
        {
            var now = Now();
            var linked = await persistence.UpsertConnectionAsync(
                new GitProviderConnectionLink(
                    choice.TenantId,
                    choice.User.UserId,
                    choice.TechnicalName,
                    installation,
                    GitProviderAudit.User(choice.User),
                    now),
                new GitHubSetupToSpend(setup, tokenHash),
                cancellationToken);
            return linked switch
            {
                LinkedGitProviderConnection connection => connection,
                GitHubSetupNotFound missing => missing,
                GitProviderConnectionOwnershipRejected rejected => rejected,
                GitProviderConnectionNameConflict conflict => conflict,
                GitProviderConnectionNameMismatch mismatch => mismatch,
            };
        }
    }

    private DateTime Now() => timeProvider.GetUtcNow().UtcDateTime;
}
