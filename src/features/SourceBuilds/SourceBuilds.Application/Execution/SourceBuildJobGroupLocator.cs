// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.SourceBuilds.Application.Mongo;
using Pole.Features.SourceBuilds.Domain;

namespace Pole.Features.SourceBuilds.Application.Execution;

/// <summary>
///     Finds the group of a build the caller can see: the group the job stored when it was queued, so a build stays
///     authorized after its configuration or WebService is deleted. A job outside the read scope is reported with
///     <see cref="NotFound" />, the feature's own 404.
/// </summary>
internal sealed class SourceBuildJobGroupLocator(
    IMongoCollection<SourceBuildJob> jobs
) : IResourceGroupLocator<SourceBuildJob>
{
    public static ResourceNotFoundProblem NotFound { get; } = new(
        "source-builds.jobs.not-found",
        "Source build job not found",
        "buildJobId");

    public Task<string?> LocateAsync(
        TenantReadScope scope,
        string resourceId,
        CancellationToken cancellationToken) => jobs
        .Find(SourceBuildJobFilters.VisibleById(scope, resourceId))
        .Project(job => (string?)job.ResourceGroupId)
        .FirstOrDefaultAsync(cancellationToken);
}
