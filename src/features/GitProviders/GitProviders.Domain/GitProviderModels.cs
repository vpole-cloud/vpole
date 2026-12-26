// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using Pole.Multitenancy.Primitives;
using Pole.Workloads;

namespace Pole.Features.GitProviders.Domain;

public enum GitProviderKind
{
    GitHub,
}

public enum GitProviderAccountType
{
    User,
    Organization,
}

public enum GitProviderRepositorySelection
{
    All,
    Selected,
}

public sealed record GitProviderConnection(
    [property: BsonId]
    [property: BsonRepresentation(BsonType.ObjectId)]
    string Id,
    string TenantId,
    string TechnicalName,
    GitProviderKind Provider,
    string ExternalInstallationId,
    string AccountId,
    string AccountLogin,
    GitProviderAccountType AccountType,
    GitProviderRepositorySelection RepositorySelection,
    string CreatedByUserId,
    long ReferenceFence,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc
) : ITenantOwned;

public static class GitProviderConnectionFactory
{
    public static CreateOptions DefaultOptions =>
        new(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow, DateTime.UtcNow);

    public static GitProviderConnection Create(
        string tenantId,
        string technicalName,
        GitProviderKind provider,
        string externalInstallationId,
        string accountId,
        string accountLogin,
        GitProviderAccountType accountType,
        GitProviderRepositorySelection repositorySelection,
        string createdByUserId,
        CreateOptions options) => new(
        options.Id,
        tenantId,
        ResourceTechnicalName.Require(technicalName),
        provider,
        externalInstallationId,
        accountId,
        accountLogin,
        accountType,
        repositorySelection,
        createdByUserId,
        0,
        options.CreatedAtUtc,
        options.UpdatedAtUtc);

    public sealed record CreateOptions(
        string Id,
        DateTime CreatedAtUtc,
        DateTime UpdatedAtUtc
    );
}

public sealed record GitHubSetupAttempt(
    [property: BsonId]
    [property: BsonRepresentation(BsonType.ObjectId)]
    string Id,
    string TenantId,
    string InitiatedByUserId,
    GitHubSetupState State,
    DateTime CreatedAtUtc,
    DateTime ExpiresAtUtc
) : ITenantOwned;

[BsonDiscriminator(RootClass = true)]
[BsonKnownTypes(
    typeof(AwaitingGitHubInstallation),
    typeof(AwaitingGitHubOAuth),
    typeof(AwaitingGitHubConfirmation),
    typeof(AwaitingGitHubAuthorization),
    typeof(AwaitingGitHubInstallationChoice),
    typeof(ConsumedGitHubSetup))]
public abstract record GitHubSetupState;

public sealed record AwaitingGitHubInstallation(
    string InstallStateHash,
    string TechnicalName
) : GitHubSetupState;

public sealed record AwaitingGitHubOAuth(
    string OAuthStateHash,
    string ProtectedCodeVerifier,
    string TechnicalName,
    GitHubInstallationMetadata Installation
) : GitHubSetupState;

/// <summary>
///     GitHub verified the installation. The user who started the setup must still confirm it with their own
///     session, because anyone can follow the GitHub links.
/// </summary>
public sealed record AwaitingGitHubConfirmation(
    string ConfirmationTokenHash,
    string TechnicalName,
    GitHubInstallationMetadata Installation
) : GitHubSetupState;

/// <summary>The user authorizes the app first and then chooses among the installations they can see.</summary>
public sealed record AwaitingGitHubAuthorization(
    string OAuthStateHash,
    string ProtectedCodeVerifier
) : GitHubSetupState;

/// <summary>
///     The installations that GitHub showed to whoever authorized the app, already checked. The user who started
///     the setup must still choose one with their own session, because anyone can follow the GitHub links.
/// </summary>
public sealed record AwaitingGitHubInstallationChoice(
    string ConfirmationTokenHash,
    ImmutableList<CheckedGitHubInstallation> Installations,
    bool HasMore
) : GitHubSetupState;

public sealed record ConsumedGitHubSetup(
    DateTime ConsumedAtUtc
) : GitHubSetupState;

public sealed record GitHubInstallationMetadata(
    string ExternalInstallationId,
    string AccountId,
    string AccountLogin,
    GitProviderAccountType AccountType,
    GitProviderRepositorySelection RepositorySelection
);

public enum GitHubInstallationStatus
{
    Available,

    /// <summary>The installation has repositories that the user cannot read.</summary>
    IncompleteAccess,
    Suspended,
    ContentsPermissionRequired,

    /// <summary>GitHub gave no usable answer, which says nothing about the access of the user.</summary>
    CheckFailed,
}

/// <param name="RepositoryCount">
///     All repositories of the installation; null when the user cannot read all of them or they were not counted.
/// </param>
public sealed record CheckedGitHubInstallation(
    GitHubInstallationMetadata Installation,
    GitHubInstallationStatus Status,
    int? RepositoryCount,
    string? WebUrl
);

public static class GitHubSetupAttemptFactory
{
    public static CreateOptions DefaultOptions =>
        new(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow, DateTime.UtcNow.AddMinutes(10));

    public static GitHubSetupAttempt Create(
        string tenantId,
        string initiatedByUserId,
        string technicalName,
        string installStateHash,
        CreateOptions options) => new(
        options.Id,
        tenantId,
        initiatedByUserId,
        new AwaitingGitHubInstallation(installStateHash, ResourceTechnicalName.Require(technicalName)),
        options.CreatedAtUtc,
        options.ExpiresAtUtc);

    public static GitHubSetupAttempt CreateAuthorization(
        string tenantId,
        string initiatedByUserId,
        AwaitingGitHubAuthorization authorization,
        CreateOptions options) => new(
        options.Id,
        tenantId,
        initiatedByUserId,
        authorization,
        options.CreatedAtUtc,
        options.ExpiresAtUtc);

    public sealed record CreateOptions(
        string Id,
        DateTime CreatedAtUtc,
        DateTime ExpiresAtUtc
    );
}

public enum SourceBuildPlanKind
{
    Dockerfile,
    DotNet,
    Node,
}

public enum SourceBuildPlanConfidence
{
    High,
    Medium,
    Low,
}

public sealed record SourceBuildPlan(
    string CandidateKey,
    SourceBuildPlanKind Kind,
    string DisplayName,
    string SourceRoot,
    string ManifestPath,
    SourceBuildPlanConfidence Confidence,
    ImmutableList<string> Signals,
    ImmutableList<string> Warnings,
    ImmutableList<string> Commands,
    string? StartCommand,
    string DockerfilePreview
);

public sealed record SourceRepositoryAnalysis(
    string Branch,
    string CommitSha,
    DateTime AnalyzedAtUtc,
    ImmutableList<string> DetectedFiles,
    ImmutableList<SourceBuildPlan> Candidates
);

public sealed record SourceRepository(
    [property: BsonId]
    [property: BsonRepresentation(BsonType.ObjectId)]
    string Id,
    string TenantId,
    string TechnicalName,
    string ConnectionId,
    string ExternalRepositoryId,
    string RepositoryFullName,
    string RepositoryUrl,
    bool IsPrivate,
    string Branch,
    long Revision,
    long ReferenceFence,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc
) : ITenantOwned;

public static class SourceRepositoryFactory
{
    public static CreateOptions DefaultOptions =>
        new(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow, DateTime.UtcNow);

    public static SourceRepository Create(
        string tenantId,
        string technicalName,
        string connectionId,
        string externalRepositoryId,
        string repositoryFullName,
        string repositoryUrl,
        bool isPrivate,
        string branch,
        CreateOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(externalRepositoryId);
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);

        return new SourceRepository(
            options.Id,
            tenantId,
            ResourceTechnicalName.Require(technicalName),
            connectionId,
            externalRepositoryId,
            repositoryFullName,
            repositoryUrl,
            isPrivate,
            branch,
            1,
            0,
            options.CreatedAtUtc,
            options.UpdatedAtUtc);
    }

    public sealed record CreateOptions(
        string Id,
        DateTime CreatedAtUtc,
        DateTime UpdatedAtUtc
    );
}
