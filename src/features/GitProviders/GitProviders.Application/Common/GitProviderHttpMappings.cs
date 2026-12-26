// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using Pole.ASP.Helpers;
using Pole.Features.GitProviders.Application.GitHub;
using Pole.Features.GitProviders.Application.ProviderOperations;
using Pole.Features.GitProviders.Application.Setup;
using Pole.Features.GitProviders.Contracts;

namespace Pole.Features.GitProviders.Application.Common;

public static class GitProviderHttpMappings
{
    public static HttpProblem MapAnalyzeError(AnalyzeProviderRepositoryError error) => error switch
    {
        GitProviderConnectionNotFound notFound => MapConnectionNotFound(notFound),
        GitProviderRepositoryAccessError accessError => MapRepositoryAccessError(accessError),
        RepositorySourceSnapshotTooLarge tooLarge => MapSnapshotTooLarge(tooLarge),
    };

    public static HttpProblem MapRepositoryAccessError(GitProviderRepositoryAccessError error) => error switch
    {
        GitProviderUnsupported unsupported => MapProviderUnsupported(unsupported),
        GitProviderUnavailable unavailable => MapProviderUnavailable(unavailable),
    };

    public static HttpProblem MapGitHubIntegrationNotConfigured(GitHubIntegrationNotConfigured _) => Problem(
        HttpStatusCode.Conflict,
        "git-providers.github.not-configured",
        "GitHub App integration is not configured");

    public static HttpProblem MapGitHubSetupNotFound(GitHubSetupNotFound _) => Problem(
        HttpStatusCode.NotFound,
        "git-providers.github.setup-not-found",
        "The GitHub setup expired, was already used, or was started by another user or tenant");

    public static HttpProblem MapGitHubInstallationNotAvailable(GitHubInstallationNotAvailable _) => Problem(
        HttpStatusCode.Conflict,
        "git-providers.github.installation-not-available",
        "This GitHub installation cannot be connected with this setup");

    public static HttpProblem MapGitHubInstallationChanged(GitHubInstallationChanged _) => Problem(
        HttpStatusCode.Conflict,
        "git-providers.github.installation-changed",
        "This GitHub installation changed after it was checked; start the setup again");

    public static HttpProblem MapConnectionOwnershipRejected(GitProviderConnectionOwnershipRejected _) => Problem(
        HttpStatusCode.Conflict,
        "git-providers.github.installation-already-linked",
        "This GitHub installation belongs to another tenant");

    public static HttpProblem MapConnectionNameConflict(GitProviderConnectionNameConflict conflict) => Problem(
        HttpStatusCode.Conflict,
        "git-providers.connections.name-conflict",
        "The connection technical name is already used",
        ("technicalName", conflict.TechnicalName));

    public static HttpProblem MapConnectionNameMismatch(GitProviderConnectionNameMismatch mismatch) => Problem(
        HttpStatusCode.Conflict,
        "git-providers.connections.name-mismatch",
        "This installation is already connected with another technical name",
        ("technicalName", mismatch.TechnicalName));

    public static HttpProblem MapConnectionNotFound(GitProviderConnectionNotFound notFound) => Problem(
        HttpStatusCode.NotFound,
        "git-providers.connections.not-found",
        "Git provider connection not found",
        ("connectionId", notFound.ConnectionId));

    public static HttpProblem MapConnectionHasSourceRepositories(GitProviderConnectionHasSourceRepositories conflict) =>
        Problem(
            HttpStatusCode.Conflict,
            "git-providers.connections.has-source-repositories",
            "Unlink source repositories before deleting this provider connection",
            ("connectionId", conflict.ConnectionId));

    public static HttpProblem MapConnectionHasGitOpsSources(GitProviderConnectionHasGitOpsSources conflict)
    {
        const string code = "git-providers.connections.has-gitops-sources";
        const string title = "Move or detach the GitOps sources that use this provider connection before deleting it";
        return conflict.Known is { } known
            ? Problem(
                HttpStatusCode.Conflict,
                code,
                title,
                ("connectionId", conflict.ConnectionId),
                ("sources", known.Sources),
                ("sourceCount", known.Total))
            : Problem(HttpStatusCode.Conflict, code, title, ("connectionId", conflict.ConnectionId));
    }

    public static HttpProblem MapSourceRepositoryNotFound(SourceRepositoryNotFound notFound) => Problem(
        HttpStatusCode.NotFound,
        "git-providers.source-repositories.not-found",
        "Source repository not found",
        ("sourceRepositoryId", notFound.SourceRepositoryId));

    public static HttpProblem MapSourceRepositoryAlreadyLinked(SourceRepositoryAlreadyLinked conflict) => Problem(
        HttpStatusCode.Conflict,
        "git-providers.source-repositories.already-linked",
        "This repository branch is already linked",
        ("connectionId", conflict.ConnectionId),
        ("repositoryId", conflict.RepositoryId),
        ("branch", conflict.Branch));

    public static HttpProblem MapSourceRepositoryNameConflict(SourceRepositoryNameConflict conflict) => Problem(
        HttpStatusCode.Conflict,
        "git-providers.source-repositories.name-conflict",
        "The source repository technical name is already used",
        ("technicalName", conflict.TechnicalName));

    public static HttpProblem MapSourceRepositoryGitOwned(SourceRepositoryGitOwned conflict) => Problem(
        HttpStatusCode.Conflict,
        "git-providers.source-repositories.git-owned",
        "The source repository is managed by GitOps",
        ("sourceRepositoryId", conflict.SourceRepositoryId));

    public static HttpProblem MapSourceRepositoryRemoteNotFound(SourceRepositoryRemoteNotFound _) => Problem(
        HttpStatusCode.NotFound,
        "git-providers.source-repositories.remote-not-found",
        "The remote repository was not found");

    public static HttpProblem MapSourceRepositoryBranchNotFound(SourceRepositoryBranchNotFound missing) => Problem(
        HttpStatusCode.NotFound,
        "git-providers.source-repositories.branch-not-found",
        "The repository branch was not found",
        ("branch", missing.Branch));

    public static HttpProblem MapSourceRepositoryAccessDenied(SourceRepositoryAccessDenied _) => Problem(
        HttpStatusCode.Forbidden,
        "git-providers.source-repositories.access-denied",
        "Current repository access is unavailable");

    public static HttpProblem MapSourceRepositoryUnavailable(SourceRepositoryUnavailable _) => Problem(
        HttpStatusCode.ServiceUnavailable,
        "git-providers.source-repositories.unavailable",
        "The repository provider is temporarily unavailable");

    public static HttpProblem
        MapSourceRepositoryHasBuildConfiguration(SourceRepositoryHasBuildConfiguration conflict) => Problem(
        HttpStatusCode.Conflict,
        "git-providers.source-repositories.has-build-configuration",
        "Delete the source build configuration before unlinking this repository",
        ("sourceRepositoryId", conflict.SourceRepositoryId));

    public static HttpProblem MapSnapshotTooLarge(RepositorySourceSnapshotTooLarge _) => Problem(
        HttpStatusCode.UnprocessableEntity,
        "git-providers.repository-analysis.snapshot-too-large",
        "The repository tree is too large for automatic analysis");

    public static HttpProblem MapProviderUnsupported(GitProviderUnsupported unsupported) => Problem(
        HttpStatusCode.UnprocessableEntity,
        "git-providers.provider.unsupported",
        "The git provider connection is not supported",
        ("provider", unsupported.Provider));

    public static HttpProblem MapProviderUnavailable(GitProviderUnavailable unavailable) => Problem(
        HttpStatusCode.BadGateway,
        "git-providers.provider.unavailable",
        "The git provider could not complete the repository request",
        ("provider", unavailable.Provider));

    private static HttpProblem Problem(
        HttpStatusCode status,
        string code,
        string title,
        params (string Name, object Value)[] extensions) => new(
        (int)status,
        PoleProblemTypeId.FromCode(code),
        title,
        code,
        extensions: extensions.ToDictionary(extension => extension.Name, extension => extension.Value));
}
