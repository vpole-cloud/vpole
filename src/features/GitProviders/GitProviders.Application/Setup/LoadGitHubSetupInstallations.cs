// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.GitProviders.Application.Common;
using Pole.Features.GitProviders.Application.Connections;
using Pole.Features.GitProviders.Application.GitHub;

namespace Pole.Features.GitProviders.Application.Setup;

/// <summary>
///     Reads the installations that a setup checked. Only the user and the tenant that started the setup can read
///     them, and reading does not spend the setup.
/// </summary>
public delegate Task<LoadGitHubSetupInstallationsOutcome> LoadGitHubSetupInstallations(
    GitHubSetupReference setup,
    CancellationToken cancellationToken = default);

/// <summary>A setup as its user and tenant refer to it. The token alone gives nothing to anyone else.</summary>
public sealed record GitHubSetupReference(
    string TenantId,
    string UserId,
    string SetupToken
);

public union LoadGitHubSetupInstallationsOutcome(GitHubSetupInstallationsDto, GitHubSetupNotFound);

internal sealed class GitHubSetupInstallationsLoader(
    GitHubSetupPersistence persistence,
    LoadGitProviderConnections loadConnections,
    GitHubSetupTokenService tokenService,
    TimeProvider timeProvider
)
{
    public async Task<LoadGitHubSetupInstallationsOutcome> InvokeAsync(
        GitHubSetupReference setup,
        CancellationToken cancellationToken = default)
    {
        var choice = await persistence.FindChoiceAsync(
            setup,
            tokenService.Hash(setup.SetupToken),
            timeProvider.GetUtcNow().UtcDateTime,
            cancellationToken);
        if (choice is null)
            return new GitHubSetupNotFound();

        var names = (await loadConnections(setup.TenantId, cancellationToken)).ToDictionary(
            connection => connection.ExternalInstallationId,
            connection => connection.TechnicalName,
            StringComparer.Ordinal);
        return new GitHubSetupInstallationsDto(
            choice.Installations
                .Select(item => new GitHubSetupInstallationDto(
                    item.Installation.ExternalInstallationId,
                    item.Installation.AccountLogin,
                    item.Installation.AccountType,
                    item.Installation.RepositorySelection,
                    item.RepositoryCount,
                    item.Status,
                    names.GetValueOrDefault(item.Installation.ExternalInstallationId),
                    item.WebUrl))
                .ToArray(),
            choice.HasMore);
    }
}
