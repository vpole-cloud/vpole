// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitProviders.Domain;

namespace Pole.Features.GitProviders.Application.Common;

public sealed record GitProviderConnectionDto(
    string Id,
    string TechnicalName,
    string Provider,
    string AccountLogin,
    string AccountType,
    string RepositorySelection,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc
);

public sealed record BeginGitHubInstallationResponse(
    string InstallUrl,
    DateTime ExpiresAtUtc
);

public sealed record CompleteGitHubInstallationResponse(
    string ConnectionId
);

public sealed record AuthorizeGitHubResponse(
    string AuthorizeUrl,
    DateTime ExpiresAtUtc
);

/// <summary>An installation of the GitHub App that the user of a setup can see on GitHub.</summary>
/// <param name="RepositoryCount">
///     All repositories of the installation; null when the user cannot read all of them or they were not counted.
/// </param>
/// <param name="ConnectedAs">The name of the connection when the current tenant already uses the installation.</param>
/// <param name="GitHubUrl">The page of the installation on GitHub, when GitHub gave a usable address.</param>
public sealed record GitHubSetupInstallationDto(
    string InstallationId,
    string AccountLogin,
    GitProviderAccountType AccountType,
    GitProviderRepositorySelection RepositorySelection,
    int? RepositoryCount,
    GitHubInstallationStatus Status,
    string? ConnectedAs,
    string? GitHubUrl
);

public sealed record GitHubSetupInstallationsDto(
    IReadOnlyList<GitHubSetupInstallationDto> Items,
    bool HasMore
);

public sealed record ProviderRepositoryDto(
    string Id,
    string Name,
    string FullName,
    string HtmlUrl,
    bool IsPrivate,
    string DefaultBranch,
    DateTime? UpdatedAtUtc
);

public sealed record ProviderBranchDto(
    string Name,
    string CommitSha,
    bool IsProtected
);

public sealed record ProviderPage<T>(
    IReadOnlyList<T> Items,
    int Page,
    int PageSize,
    bool HasMore
);

public sealed record AnalyzeRepositoryRequestBody(
    string Branch
);

public sealed record LinkSourceRepositoryRequestBody(
    string TechnicalName,
    string Branch
);

public sealed record RepositoryAnalysisDto(
    string RepositoryId,
    string RepositoryFullName,
    string Branch,
    string CommitSha,
    DateTime AnalyzedAtUtc,
    IReadOnlyList<string> DetectedFiles,
    IReadOnlyList<SourceBuildPlanDto> Candidates
);

public sealed record SourceBuildPlanDto(
    string CandidateKey,
    string Kind,
    string DisplayName,
    string SourceRoot,
    string ManifestPath,
    string Confidence,
    IReadOnlyList<string> Signals,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Commands,
    string? StartCommand,
    string DockerfilePreview
);

public sealed record SourceRepositoryDto(
    string Id,
    string TechnicalName,
    string ConnectionId,
    string ExternalRepositoryId,
    string RepositoryFullName,
    string RepositoryUrl,
    bool IsPrivate,
    string Branch,
    long Revision,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    GitResourceStatus? GitOps
);

public static class GitProviderDtoExtensions
{
    public static GitProviderConnectionDto ToDto(this GitProviderConnection connection) => new(
        connection.Id,
        connection.TechnicalName,
        connection.Provider.ToString(),
        connection.AccountLogin,
        connection.AccountType.ToString(),
        connection.RepositorySelection.ToString(),
        connection.CreatedAtUtc,
        connection.UpdatedAtUtc);

    public static SourceBuildPlanDto ToDto(this SourceBuildPlan plan) => new(
        plan.CandidateKey,
        plan.Kind.ToString(),
        plan.DisplayName,
        plan.SourceRoot,
        plan.ManifestPath,
        plan.Confidence.ToString(),
        plan.Signals,
        plan.Warnings,
        plan.Commands,
        plan.StartCommand,
        plan.DockerfilePreview);

    public static SourceRepositoryDto ToDto(this SourceRepository repository) => new(
        repository.Id,
        repository.TechnicalName,
        repository.ConnectionId,
        repository.ExternalRepositoryId,
        repository.RepositoryFullName,
        repository.RepositoryUrl,
        repository.IsPrivate,
        repository.Branch,
        repository.Revision,
        repository.CreatedAtUtc,
        repository.UpdatedAtUtc,
        null);

    public static RepositoryAnalysisDto ToDto(this SourceRepositoryAnalysis analysis, ProviderRepository repository) =>
        new(
            repository.Id,
            repository.FullName,
            analysis.Branch,
            analysis.CommitSha,
            analysis.AnalyzedAtUtc,
            analysis.DetectedFiles,
            analysis.Candidates.Select(candidate => candidate.ToDto()).ToArray());
}

public sealed record ProviderRepository(
    string Id,
    string Name,
    string FullName,
    string HtmlUrl,
    bool IsPrivate,
    string DefaultBranch,
    DateTime? UpdatedAtUtc
);

public sealed record ProviderBranch(
    string Name,
    string CommitSha,
    bool IsProtected
);

public sealed record RepositorySourceSnapshot(
    ProviderRepository Repository,
    string Branch,
    string CommitSha,
    ImmutableList<string> Paths,
    ImmutableDictionary<string, string> FileContents,
    bool IsTruncated
);
