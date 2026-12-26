// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.SourceBuilds.Contracts;
using Pole.Features.WebServices.Application.Auditing;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application.Changes;

internal static class WebServiceChanges
{
    /// <summary>
    ///     Merges the two histories into one page. Both lists are newest first and may have one item more than the page,
    ///     which says that there are older ones. A build with a release has no row of its own, because its release has it.
    /// </summary>
    public static WebServiceChangeRows Merge(
        IReadOnlyList<WebServiceRelease> releases,
        IReadOnlyList<SourceBuildSummary> builds,
        IReadOnlySet<string> releasedBuilds,
        WebServiceChangeCursor? after,
        int pageSize)
    {
        var rows = new List<WebServiceChangeRow>(pageSize);
        var release = 0;
        var build = 0;
        SkipReleasedBuilds();
        while (rows.Count < pageSize)
        {
            var nextRelease = release < releases.Count ? releases[release] : null;
            var nextBuild = build < builds.Count ? builds[build] : null;
            // Older builds were not read, and one of them can be newer than this release.
            if (nextBuild is null && builds.Count > pageSize && nextRelease is not null &&
                nextRelease.RequestedAtUtc < builds[^1].CreatedAtUtc)
                break;
            if (nextRelease is not null && (nextBuild is null || nextRelease.RequestedAtUtc >= nextBuild.CreatedAtUtc))
            {
                rows.Add(new WebServiceChangeRow(nextRelease, null));
                release++;
            }
            else if (nextBuild is not null)
            {
                rows.Add(new WebServiceChangeRow(null, nextBuild));
                build++;
                SkipReleasedBuilds();
            }
            else
                break;
        }

        var hasMore = release < releases.Count || build < builds.Count || builds.Count > pageSize;
        return new WebServiceChangeRows(
            rows,
            hasMore
                ? new WebServiceChangeCursor(
                    release > 0 ? releases[release - 1].ResourceRevision : after?.ReleaseRevision,
                    build > 0
                        ? new SourceBuildPosition(builds[build - 1].CreatedAtUtc, builds[build - 1].Id)
                        : after?.Build)
                : null);

        void SkipReleasedBuilds()
        {
            while (build < builds.Count && releasedBuilds.Contains(builds[build].Id))
                build++;
        }
    }

    public static string? BuildId(WebServiceRelease release) =>
        (release.Provenance as SourceBuildReleaseProvenance)?.BuildJobId;

    public static WebServiceChangeDto ToChange(SourceBuildSummary build) => new(
        build.Id,
        nameof(WebServiceReleaseAction.SourceBuild),
        build.CreatedAtUtc,
        new WebServiceChangeUserDto(build.RequestedByUserId, build.RequestedByEmail),
        new WebServiceChangeCommitDto(build.CommitSha, build.CommitTitle),
        build.Failure is null ? null :
        build.Progress is SourceBuildProgress.Failed ? WebServiceChangeStep.Build : WebServiceChangeStep.Release,
        build.Failure is { } failure ? new WebServiceChangeFailureDto(failure.Code, failure.Message) : null,
        ToBuild(build),
        null);

    public static WebServiceChangeDto ToChange(
        WebService service,
        WebServiceRelease release,
        SourceBuildSummary? build,
        bool isCurrent,
        bool managedByGit)
    {
        var failed = release.Outcome is WebServiceReleaseOutcome.Failed;
        return new WebServiceChangeDto(
            BuildId(release) ?? release.Id,
            release.Action.ToString(),
            release.RequestedAtUtc,
            ToActor(release),
            ToCommit(release.Provenance, build),
            failed ? WebServiceChangeStep.Rollout : null,
            failed
                ? new WebServiceChangeFailureDto(
                    release.Deployment.FailureCode ?? "Unknown",
                    release.Deployment.FailureMessage)
                : null,
            build is null ? null : ToBuild(build),
            new WebServiceChangeReleaseDto(
                release.Id,
                release.ResourceRevision,
                release.Outcome.ToString(),
                isCurrent,
                release.RequestedAtUtc,
                release.CompletedAtUtc,
                release.Spec.Image.ResolvedImage is { } image
                    ? new WebServiceChangeImageDto(image.Server, image.Name, image.Tag, Digest(release.Provenance))
                    : null,
                release.Changes?.Select(ToField).ToArray(),
                WebServiceRollback.Check(service, release, managedByGit)));
    }

    public static WebServiceChangeDetailsDto ToDetails(
        WebServiceChangeDto change,
        WebServiceRelease? release,
        bool buildsIncluded)
    {
        var external = release?.Provenance as ExternalImageTagUpdateProvenance;
        var config = release?.Spec.Config;
        return new WebServiceChangeDetailsDto(
            change,
            buildsIncluded,
            external?.Source,
            external?.BuildUrl,
            config is null
                ? null
                : config.EnvironmentVariables.Count + config.ConnectionEnvironmentReferences.Count +
                config.SecretEnvironmentReferences.Count,
            config?.PortMappings.Count,
            release?.Deployment.ResourceDeploymentId,
            release?.Deployment.DeploymentGeneration,
            release?.TraceId,
            release?.CorrelationId);
    }

    private static WebServiceChangeBuildDto ToBuild(SourceBuildSummary build) => new(
        build.Id,
        build.SourceRepositoryId,
        build.Branch,
        build.Progress.ToString(),
        build.Phase,
        build.CreatedAtUtc,
        build.StartedAtUtc,
        build.FinishedAtUtc);

    private static WebServiceChangeActorDto? ToActor(WebServiceRelease release) => release switch
    {
        { Provenance: GitOpsReleaseProvenance gitOps } => new WebServiceChangeAutomationDto(
            WebServiceAudit.GitOpsSourceType,
            gitOps.SourceId,
            gitOps.RunId),
        {
            Provenance: ExternalImageTagUpdateProvenance
            {
                DeploymentTokenId: { } tokenId, DeploymentTokenName: { } tokenName,
            },
        } => new WebServiceChangeCredentialDto(WebServiceAudit.DeploymentTokenType, tokenId, tokenName),
        { ActorUserId: { } userId } => new WebServiceChangeUserDto(userId, release.ActorEmail),
        _ => null,
    };

    private static WebServiceChangeCommitDto? ToCommit(
        WebServiceReleaseProvenance? provenance,
        SourceBuildSummary? build) => provenance switch
    {
        SourceBuildReleaseProvenance source => new WebServiceChangeCommitDto(source.CommitSha, build?.CommitTitle),
        GitOpsReleaseProvenance gitOps => new WebServiceChangeCommitDto(gitOps.CommitSha, null),
        ExternalImageTagUpdateProvenance { CommitSha: { } sha } => new WebServiceChangeCommitDto(sha, null),
        _ => null,
    };

    private static string? Digest(WebServiceReleaseProvenance? provenance) => provenance switch
    {
        SourceBuildReleaseProvenance source => source.ImageDigest,
        ExternalImageTagUpdateProvenance external => external.ImageDigest,
        _ => null,
    };

    private static WebServiceChangedFieldDto ToField(WebServiceReleaseChange change) => new(
        change.Field,
        change.Values is { } values ? new WebServiceChangedValuesDto(values.Before, values.After) : null);
}

/// <summary>Exactly one of the two is set.</summary>
internal sealed record WebServiceChangeRow(
    WebServiceRelease? Release,
    SourceBuildSummary? Build
);

internal sealed record WebServiceChangeRows(
    IReadOnlyList<WebServiceChangeRow> Rows,
    WebServiceChangeCursor? Next
);
