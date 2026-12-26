// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Pole.Features.GitProviders.Application.Common;
using Pole.Features.GitProviders.Contracts;
using Pole.Features.GitProviders.Domain;

namespace Pole.Features.GitProviders.Application.GitHub;

internal sealed record CheckedGitHubInstallations(
    ImmutableList<CheckedGitHubInstallation> Items,
    bool HasMore
);

/// <summary>The installation is no longer what the user's access was compared with.</summary>
public sealed record GitHubInstallationChanged;

internal union GitHubInstallationRecheck(
    GitHubInstallationMetadata,
    GitHubInstallationChanged,
    GitProviderUnavailable);

/// <summary>
///     Decides which installations a user may connect. A connection reads every repository of its installation, so
///     the user must be able to read all of them as well.
/// </summary>
internal sealed class GitHubInstallationChecks(
    IGitHubAppClient gitHubClient,
    TimeProvider timeProvider,
    ILogger<GitHubInstallationChecks> logger
)
{
    private const int MaxInstallations = 100;
    private const int MaxParallelChecks = 5;
    private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(20);

    /// <summary>Checks everything that needs the user's token, so the caller can drop the token afterwards.</summary>
    internal async Task<CheckedGitHubInstallations> CheckAllAsync(
        string userAccessToken,
        CancellationToken cancellationToken)
    {
        using var timeLimit = new CancellationTokenSource(TimeLimit, timeProvider);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeLimit.Token);
        var installations = await gitHubClient.GetUserInstallationsAsync(
            userAccessToken,
            1,
            MaxInstallations,
            deadline.Token);
        var checks = new CheckedGitHubInstallation[installations.Items.Count];
        await Parallel.ForAsync(
            0,
            checks.Length,
            new ParallelOptions { MaxDegreeOfParallelism = MaxParallelChecks, CancellationToken = cancellationToken },
            async (index, requestCancellation) => checks[index] = await CheckAsync(
                installations.Items[index],
                userAccessToken,
                deadline.Token,
                requestCancellation));
        return new CheckedGitHubInstallations([.. checks], installations.HasMore);
    }

    /// <summary>
    ///     Reads a chosen installation again, as the app. The number of repositories stands for the set that the user's
    ///     access was compared with, so an exchange of one repository for another stays unseen.
    /// </summary>
    internal async Task<GitHubInstallationRecheck> RecheckAsync(
        CheckedGitHubInstallation chosen,
        CancellationToken cancellationToken)
    {
        using var timeLimit = new CancellationTokenSource(TimeLimit, timeProvider);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeLimit.Token);
        var installationId = chosen.Installation.ExternalInstallationId;
        try
        {
            var current = await gitHubClient.GetInstallationAsync(installationId, deadline.Token);
            if (current.IsSuspended || !current.CanReadContents())
                return new GitHubInstallationChanged();

            var repositories = await gitHubClient.CountInstallationRepositoriesAsync(installationId, deadline.Token);
            return repositories == chosen.RepositoryCount ? current.ToMetadata() : new GitHubInstallationChanged();
        }
        catch (GitHubApiException exception) when (exception.StatusCode is HttpStatusCode.NotFound)
        {
            return new GitHubInstallationChanged();
        }
        catch (Exception exception) when (exception.IsGitHubFailure(cancellationToken))
        {
            LogFailure(installationId, exception);
            return new GitProviderUnavailable("GitHub");
        }
    }

    private async Task<CheckedGitHubInstallation> CheckAsync(
        GitHubInstallation installation,
        string userAccessToken,
        CancellationToken deadline,
        CancellationToken cancellationToken)
    {
        if (installation.IsSuspended)
            return Result(GitHubInstallationStatus.Suspended, null);
        if (!installation.CanReadContents())
            return Result(GitHubInstallationStatus.ContentsPermissionRequired, null);

        try
        {
            var readable = await gitHubClient.CountUserRepositoriesAsync(userAccessToken, installation.Id, deadline);
            var installed = await gitHubClient.CountInstallationRepositoriesAsync(installation.Id, deadline);
            // The user's repositories are a subset of the installation's, so equal numbers mean the same repositories.
            // An installation without repositories shows nothing about the access of the user.
            if (readable > 0 && readable == installed)
                return Result(GitHubInstallationStatus.Available, installed);

            // GitHub does not tell the user how many repositories they cannot read, so the list does not either.
            return Result(GitHubInstallationStatus.IncompleteAccess, installed == 0 ? 0 : null);
        }
        catch (Exception exception) when (exception.IsGitHubFailure(cancellationToken))
        {
            LogFailure(installation.Id, exception);
            return Result(GitHubInstallationStatus.CheckFailed, null);
        }

        CheckedGitHubInstallation Result(GitHubInstallationStatus status, int? repositories) => new(
            installation.ToMetadata(),
            status,
            repositories,
            installation.WebUrl);
    }

    private void LogFailure(string installationId, Exception exception) => logger.LogWarning(
        "GitHub installation {InstallationId} could not be checked: {Failure}, status {StatusCode}.",
        installationId,
        exception.GetType().Name,
        (exception as GitHubApiException)?.StatusCode);
}

internal static class GitHubInstallationExtensions
{
    internal static bool CanReadContents(this GitHubInstallation installation) =>
        installation.Permissions.TryGetValue("contents", out var permission) && permission is "read" or "write";

    internal static GitHubInstallationMetadata ToMetadata(this GitHubInstallation installation) => new(
        installation.Id,
        installation.AccountId,
        installation.AccountLogin,
        installation.AccountType.Equals("Organization", StringComparison.OrdinalIgnoreCase)
            ? GitProviderAccountType.Organization
            : GitProviderAccountType.User,
        installation.RepositorySelection.Equals("all", StringComparison.OrdinalIgnoreCase)
            ? GitProviderRepositorySelection.All
            : GitProviderRepositorySelection.Selected);

    /// <summary>Whether GitHub refused, could not be reached in time or sent an answer that cannot be read.</summary>
    internal static bool IsGitHubFailure(this Exception exception, CancellationToken cancellationToken) =>
        exception is GitHubApiException or HttpRequestException or IOException or JsonException ||
        (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested);
}
