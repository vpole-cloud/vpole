// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.GitOps.Contracts;

namespace Pole.Features.GitProviders.Application.Common;

public sealed record GitHubIntegrationNotConfigured;

/// <summary>
///     The setup does not exist, expired, was already used, or was started by another user or tenant. The
///     cases are not distinguished for the caller.
/// </summary>
public sealed record GitHubSetupNotFound;

/// <summary>The setup did not offer this installation, or offered it only with a reason why it cannot be used.</summary>
public sealed record GitHubInstallationNotAvailable;

public sealed record GitProviderConnectionNotFound(
    string ConnectionId
);

public sealed record GitProviderConnectionHasSourceRepositories(
    string ConnectionId
);

/// <param name="Known">The sources, or null when the caller may not read them.</param>
public sealed record GitProviderConnectionHasGitOpsSources(
    string ConnectionId,
    GitConnectionSources? Known
);

public sealed record SourceRepositoryNotFound(
    string SourceRepositoryId
);

public sealed record SourceRepositoryAlreadyLinked(
    string ConnectionId,
    string RepositoryId,
    string Branch
);

public sealed record SourceRepositoryHasBuildConfiguration(
    string SourceRepositoryId
);

public sealed record RepositorySourceSnapshotTooLarge;

public sealed record SourceRepositoryNameConflict(
    string TechnicalName
);

public sealed record SourceRepositoryGitOwned(
    string SourceRepositoryId
);
