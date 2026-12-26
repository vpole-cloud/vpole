// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using Pole.Features.GitProviders.Application.GitHub;
using Pole.Features.GitProviders.Domain;

namespace Pole.Features.GitProviders.Application.Setup;

/// <summary>Starts a setup that lets a user choose among the installations they can see on GitHub.</summary>
public delegate Task<GitHubAuthorizationStarted> StartGitHubAuthorization(
    string tenantId,
    string userId,
    CancellationToken cancellationToken = default);

public sealed record GitHubAuthorizationStarted(
    string AuthorizeUrl,
    DateTime ExpiresAtUtc
);

internal sealed class GitHubAuthorizationStart(
    CreateGitHubSetupAttempt createAttempt,
    GitHubAuthorizationRequests authorizationRequests,
    TimeProvider timeProvider
)
{
    public async Task<GitHubAuthorizationStarted> InvokeAsync(
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        var authorization = authorizationRequests.Create();
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var attempt = GitHubSetupAttemptFactory.Create(
            tenantId,
            userId,
            new AwaitingGitHubAuthorization(
                authorization.StateHash,
                authorization.ProtectedCodeVerifier,
                InstalledId: null),
            new GitHubSetupAttemptFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), now, now.AddMinutes(10)));
        await createAttempt(attempt, cancellationToken);
        return new GitHubAuthorizationStarted(authorization.Url, attempt.ExpiresAtUtc);
    }
}
