// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.SourceBuilds.Contracts;

public enum SourceBuildProgress
{
    Queued,
    Running,

    /// <summary>The image was built. What the WebService did with it is not a part of the build.</summary>
    Built,
    Failed,
}

/// <param name="Phase">Where a running build is, or where a failed one stopped.</param>
/// <param name="Failure">
///     Why the build stopped. A build with an image can have one too: vPole could not turn the image into a release, or
///     that release failed.
/// </param>
/// <param name="FinishedAtUtc">When the build itself ended. Null for builds stored without this time.</param>
public sealed record SourceBuildSummary(
    string Id,
    string SourceRepositoryId,
    string Branch,
    string CommitSha,
    string? CommitTitle,
    string RequestedByUserId,
    string? RequestedByEmail,
    SourceBuildProgress Progress,
    string? Phase,
    SourceBuildFailure? Failure,
    DateTime CreatedAtUtc,
    DateTime? StartedAtUtc,
    DateTime? FinishedAtUtc
);

public sealed record SourceBuildFailure(
    string Code,
    string Message
);

/// <summary>The place of a build in the history of its WebService, newest first.</summary>
public sealed record SourceBuildPosition(
    DateTime CreatedAtUtc,
    string Id
);

/// <param name="ResourceGroupId">The group of the WebService, which the caller has loaded.</param>
public sealed record WebServiceSourceBuildsRequest(
    string TenantId,
    string ResourceGroupId,
    string WebServiceId
);

/// <param name="Before">Where the previous page ended. Null starts with the newest build.</param>
public sealed record WebServiceSourceBuildsPageRequest(
    WebServiceSourceBuildsRequest Builds,
    SourceBuildPosition? Before,
    int Limit
);

public sealed record SourceBuildSummaries(
    IReadOnlyList<SourceBuildSummary> Items
);

/// <summary>The caller has no permission to read builds in this group.</summary>
public sealed record SourceBuildsNotReadable;

public union ReadWebServiceSourceBuildsOutcome(SourceBuildSummaries, SourceBuildsNotReadable);

/// <summary>
///     Reads the next builds of a WebService, newest first. SourceBuilds checks its own read permission of the current
///     caller.
/// </summary>
public delegate Task<ReadWebServiceSourceBuildsOutcome> ReadWebServiceSourceBuilds(
    WebServiceSourceBuildsPageRequest request,
    CancellationToken cancellationToken = default);

/// <summary>Finds builds of a WebService by ID with the same permission check. Unknown IDs are left out.</summary>
public delegate Task<ReadWebServiceSourceBuildsOutcome> FindWebServiceSourceBuilds(
    WebServiceSourceBuildsRequest request,
    IReadOnlyCollection<string> buildIds,
    CancellationToken cancellationToken = default);
