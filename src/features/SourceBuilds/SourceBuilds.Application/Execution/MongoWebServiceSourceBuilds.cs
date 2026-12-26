// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.SourceBuilds.Application.Mongo;
using Pole.Features.SourceBuilds.Contracts;
using Pole.Features.SourceBuilds.Domain;

namespace Pole.Features.SourceBuilds.Application.Execution;

internal sealed class MongoWebServiceSourceBuilds(
    IMongoCollection<SourceBuildJob> jobs,
    ITenantPermissionEvaluator permissions
)
{
    public Task<ReadWebServiceSourceBuildsOutcome> ReadAsync(
        WebServiceSourceBuildsPageRequest request,
        CancellationToken cancellationToken) => InvokeAsync(
        request.Builds,
        () => jobs.Find(SourceBuildJobFilters.OlderThan(request.Builds, request.Before))
            .SortByDescending(item => item.CreatedAtUtc)
            .ThenByDescending(item => item.Id)
            .Limit(request.Limit)
            .ToListAsync(cancellationToken));

    public Task<ReadWebServiceSourceBuildsOutcome> FindAsync(
        WebServiceSourceBuildsRequest request,
        IReadOnlyCollection<string> buildIds,
        CancellationToken cancellationToken) => InvokeAsync(
        request,
        () => buildIds.Count == 0
            ? Task.FromResult(new List<SourceBuildJob>())
            : jobs.Find(SourceBuildJobFilters.ByIds(request, buildIds)).ToListAsync(cancellationToken));

    private async Task<ReadWebServiceSourceBuildsOutcome> InvokeAsync(
        WebServiceSourceBuildsRequest request,
        Func<Task<List<SourceBuildJob>>> read) => permissions.Has(SourceBuildsPermissions.Read, request.ResourceGroupId)
        ? new SourceBuildSummaries((await read()).Select(ToSummary).ToArray())
        : new SourceBuildsNotReadable();

    private static SourceBuildSummary ToSummary(SourceBuildJob job)
    {
        var (progress, phase) = job.State switch
        {
            QueuedSourceBuild => (SourceBuildProgress.Queued, (SourceBuildPhase?)null),
            CloningSourceBuild => (SourceBuildProgress.Running, SourceBuildPhase.Cloning),
            AnalyzingSourceBuild => (SourceBuildProgress.Running, SourceBuildPhase.Analyzing),
            BuildingSourceBuild => (SourceBuildProgress.Running, SourceBuildPhase.Building),
            PushingSourceBuild => (SourceBuildProgress.Running, SourceBuildPhase.Pushing),
            DeployingSourceBuild or SucceededSourceBuild => (SourceBuildProgress.Built, null),
            FailedSourceBuild { Phase: SourceBuildPhase.Deploying } => (SourceBuildProgress.Built, null),
            FailedSourceBuild failed => (SourceBuildProgress.Failed, failed.Phase),
            _ => throw new ArgumentOutOfRangeException(nameof(job), job.State, null),
        };
        var trigger = (ManualSourceBuildTrigger)job.Trigger;
        return new SourceBuildSummary(
            job.Id,
            job.SourceRepositoryId,
            job.Branch,
            job.CommitSha,
            job.CommitTitle,
            trigger.UserId,
            trigger.Email,
            progress,
            phase?.ToString(),
            job.State is FailedSourceBuild failure ? new SourceBuildFailure(failure.Code, failure.Message) : null,
            job.CreatedAtUtc,
            job.BuildStartedAtUtc,
            job.BuildFinishedAtUtc);
    }
}
