// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.ASP.Helpers;
using Pole.Features.GitProviders.Application.Common;
using Pole.Features.GitProviders.Application.GitHub;
using Pole.Features.GitProviders.Domain;

namespace Pole.Features.GitProviders.Application.Setup;

/// <summary>
///     Spends a setup that GitHub verified and links its installation. Only the user and the tenant that
///     started the setup can confirm it.
/// </summary>
public delegate Task<ConfirmGitHubSetupOutcome> ConfirmGitHubSetup(
    ConfirmGitHubSetupRequest request,
    CancellationToken cancellationToken = default);

public sealed record ConfirmGitHubSetupRequest(
    string TenantId,
    CurrentUser User,
    string ConfirmationToken
);

public union ConfirmGitHubSetupOutcome(
    LinkedGitProviderConnection,
    GitHubSetupNotFound,
    GitProviderConnectionOwnershipRejected,
    GitProviderConnectionNameConflict,
    GitProviderConnectionNameMismatch);

internal sealed class GitHubSetupConfirmation(
    GitHubSetupPersistence persistence,
    GitHubSetupTokenService tokenService,
    TimeProvider timeProvider
)
{
    public async Task<ConfirmGitHubSetupOutcome> InvokeAsync(
        ConfirmGitHubSetupRequest request,
        CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var attempt = await persistence.ConsumeConfirmationAsync(
            request,
            tokenService.Hash(request.ConfirmationToken),
            now,
            cancellationToken);
        if (attempt?.State is not AwaitingGitHubConfirmation confirmation)
            return new GitHubSetupNotFound();

        var linked = await persistence.UpsertConnectionAsync(
            new GitProviderConnectionLink(
                attempt.TenantId,
                attempt.InitiatedByUserId,
                confirmation.TechnicalName,
                confirmation.Installation,
                GitProviderAudit.User(request.User),
                now),
            setup: null,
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
