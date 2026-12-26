// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;

namespace Pole.Features.WebServices.Application.Changes;

/// <summary>
///     A page of the changes of a WebService, newest first. A page can have fewer changes than asked for, also when
///     <see cref="NextCursor" /> says that there are more.
/// </summary>
/// <param name="BuildsIncluded">
///     False when the caller may not read builds in this group. Builds without a release are missing then, and no change
///     says how its image was built.
/// </param>
public sealed record WebServiceChangePageDto(
    WebServiceChangeDto[] Items,
    string? NextCursor,
    bool BuildsIncluded
);

/// <summary>
///     One change of a WebService: a build, the release made from it and its deployment, or a release without a build.
/// </summary>
/// <param name="Id">The ID of the build, or of the release when there was no build. It never changes.</param>
/// <param name="Action">What was asked for: a release action, and <c>SourceBuild</c> for every build.</param>
/// <param name="OccurredAtUtc">When the release was requested, or the build when there is no release.</param>
/// <param name="Actor">Null when the change was stored without one.</param>
/// <param name="StoppedAt">Null while nothing has failed.</param>
/// <param name="Build">Null when there was no build or the caller may not read it.</param>
/// <param name="Release">Null when the build has no release.</param>
public sealed record WebServiceChangeDto(
    string Id,
    string Action,
    DateTime OccurredAtUtc,
    WebServiceChangeActorDto? Actor,
    WebServiceChangeCommitDto? Commit,
    [property: JsonConverter(typeof(JsonStringEnumConverter<WebServiceChangeStep>))]
    WebServiceChangeStep? StoppedAt,
    WebServiceChangeFailureDto? Failure,
    WebServiceChangeBuildDto? Build,
    WebServiceChangeReleaseDto? Release
);

public enum WebServiceChangeStep
{
    Build,

    /// <summary>The image was built, but vPole made no release from it.</summary>
    Release,

    /// <summary>The release was made, but Kubernetes did not take it.</summary>
    Rollout,
}

/// <param name="Title">The first line of the message. Null when it is not known or belongs to a build that is hidden.</param>
public sealed record WebServiceChangeCommitDto(
    string Sha,
    string? Title
);

public sealed record WebServiceChangeFailureDto(
    string Code,
    string? Message
);

/// <param name="Progress"><c>Queued</c>, <c>Running</c>, <c>Built</c> or <c>Failed</c>.</param>
/// <param name="Phase">Where a running build is, or where a failed one stopped.</param>
/// <param name="FinishedAtUtc">Null also for a finished build that was stored without this time.</param>
public sealed record WebServiceChangeBuildDto(
    string Id,
    string SourceRepositoryId,
    string Branch,
    string Progress,
    string? Phase,
    DateTime CreatedAtUtc,
    DateTime? StartedAtUtc,
    DateTime? FinishedAtUtc
);

/// <param name="Outcome">
///     <c>Pending</c>, <c>Succeeded</c>, <c>Failed</c> or <c>Superseded</c>. <c>Succeeded</c> means that Kubernetes took
///     the release, not that its instances are ready.
/// </param>
/// <param name="IsCurrent">Whether this is the newest release. The instances may still run an earlier one.</param>
/// <param name="Changes">Null when the release was stored without them.</param>
public sealed record WebServiceChangeReleaseDto(
    string Id,
    long Revision,
    string Outcome,
    bool IsCurrent,
    DateTime RequestedAtUtc,
    DateTime? CompletedAtUtc,
    WebServiceChangeImageDto? Image,
    WebServiceChangedFieldDto[]? Changes,
    [property: JsonConverter(typeof(JsonStringEnumConverter<WebServiceRollbackAvailability>))]
    WebServiceRollbackAvailability Rollback
);

public sealed record WebServiceChangeImageDto(
    string Server,
    string Name,
    string Tag,
    string? Digest
);

/// <summary>A changed field, as the audit record of this change shows it. Without values only the change is known.</summary>
public sealed record WebServiceChangedFieldDto(
    string Field,
    WebServiceChangedValuesDto? Values
);

/// <summary>A missing value means the field was added or removed.</summary>
public sealed record WebServiceChangedValuesDto(
    string? Before,
    string? After
);

/// <summary>Who caused the change, in the same form as the actor of an audit record.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(WebServiceChangeUserDto), "User")]
[JsonDerivedType(typeof(WebServiceChangeCredentialDto), "Credential")]
[JsonDerivedType(typeof(WebServiceChangeAutomationDto), "Automation")]
public closed record WebServiceChangeActorDto;

public sealed record WebServiceChangeUserDto(
    string UserId,
    string? Email
) : WebServiceChangeActorDto;

public sealed record WebServiceChangeCredentialDto(
    string CredentialType,
    string CredentialId,
    string Name
) : WebServiceChangeActorDto;

public sealed record WebServiceChangeAutomationDto(
    string SourceType,
    string SourceId,
    string? RunId
) : WebServiceChangeActorDto;

/// <summary>One change with what only its own page shows. Values of variables are never a part of it.</summary>
/// <param name="ExternalSource">The name that a CI system gave itself when it set the image tag.</param>
public sealed record WebServiceChangeDetailsDto(
    WebServiceChangeDto Change,
    bool BuildsIncluded,
    string? ExternalSource,
    string? ExternalBuildUrl,
    int? VariableCount,
    int? PortCount,
    string? DeploymentId,
    long? DeploymentGeneration,
    string? TraceId,
    string? CorrelationId
);
