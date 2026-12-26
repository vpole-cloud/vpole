// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using Pole.Multitenancy.Primitives;

namespace Pole.Features.WebServices.Domain;

public enum WebServiceReleaseAction
{
    Create, Update, Redeploy, Rollback, ImageTagUpdate, SourceBuild, HostnameChanged,
}

public enum WebServiceReleaseOutcome { Pending, Succeeded, Failed, Superseded }

public enum WebServiceReleaseDeploymentOutcome { Pending, Succeeded, Failed }

public sealed record WebServiceReleaseDeployment(
    string ResourceDeploymentId,
    string DeploymentTargetId,
    long ResourceRevision,
    long DeploymentGeneration,
    [property: BsonRepresentation(BsonType.String)]
    WebServiceReleaseDeploymentOutcome Outcome,
    DateTime? CompletedAtUtc,
    string? FailureCode,
    string? FailureMessage
);

/// <param name="Changes">
///     What this release changed, exactly as the audit record of the same change says it: a value only where the record
///     may carry one, and otherwise the name of the field. Null for releases stored without it.
/// </param>
public sealed record WebServiceRelease(
    [property: BsonId]
    [property: BsonRepresentation(BsonType.ObjectId)]
    string Id,
    string TenantId,
    string WebServiceId,
    long ResourceRevision,
    [property: BsonRepresentation(BsonType.String)]
    WebServiceReleaseAction Action,
    [property: BsonRepresentation(BsonType.String)]
    WebServiceReleaseOutcome Outcome,
    string? ActorUserId,
    string? ActorEmail,
    DateTime RequestedAtUtc,
    DateTime? CompletedAtUtc,
    string? FailureMessage,
    string? TraceId,
    string? CorrelationId,
    WebServiceReleaseProvenance? Provenance,
    WebServiceReleaseDeployment Deployment,
    WebServiceSpec Spec,
    WebServiceExposure Exposure,
    [property: BsonIgnoreIfNull] ImmutableList<WebServiceReleaseChange>? Changes
) : ITenantOwned;

/// <summary>A changed field. <see cref="Values" /> is null when only the change itself is recorded.</summary>
public sealed record WebServiceReleaseChange(
    string Field,
    WebServiceReleaseChangeValues? Values
);

/// <summary>A missing value means the field was added or removed.</summary>
public sealed record WebServiceReleaseChangeValues(
    string? Before,
    string? After
);

[BsonDiscriminator(RootClass = true)]
[BsonKnownTypes(
    typeof(ExternalImageTagUpdateProvenance),
    typeof(SourceBuildReleaseProvenance),
    typeof(GitOpsReleaseProvenance))]
public abstract record WebServiceReleaseProvenance;

public sealed record ExternalImageTagUpdateProvenance(
    string Source,
    string? CommitSha,
    string? BuildUrl,
    string? ImageDigest,
    string? PreviousImageTag,
    string NewImageTag,
    string ActorType,
    string? DeploymentTokenId,
    string? DeploymentTokenName
) : WebServiceReleaseProvenance;

public sealed record SourceBuildReleaseProvenance(
    string BuildJobId,
    string SourceRepositoryId,
    string CommitSha,
    string ImageDigest,
    string? PreviousImageReference,
    string NewImageReference
) : WebServiceReleaseProvenance;

public sealed record GitOpsReleaseProvenance(
    string SourceId,
    string RunId,
    string CommitSha,
    string? PreviousImageTag,
    string NewImageTag
) : WebServiceReleaseProvenance;

public static class WebServiceReleaseFactory
{
    public static WebServiceRelease CreatePending(
        string tenantId,
        string webServiceId,
        long resourceRevision,
        WebServiceReleaseAction action,
        string? actorUserId,
        string? actorEmail,
        WebServiceSpec spec,
        WebServiceReleaseDeployment deployment,
        string? traceId,
        string? correlationId,
        CreateOptions options,
        WebServiceExposure exposure,
        WebServiceReleaseProvenance? provenance = null,
        ImmutableList<WebServiceReleaseChange>? changes = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(exposure);
        ArgumentNullException.ThrowIfNull(deployment);
        var requestedAtUtc = WebServiceFactory.Utc(options.RequestedAtUtc);
        var outcome = ToReleaseOutcome(deployment.Outcome);
        return new WebServiceRelease(
            options.Id,
            tenantId,
            webServiceId,
            resourceRevision,
            action,
            outcome,
            actorUserId,
            actorEmail,
            requestedAtUtc,
            outcome is WebServiceReleaseOutcome.Pending ? null : requestedAtUtc,
            null,
            traceId,
            correlationId,
            provenance,
            deployment,
            spec,
            exposure,
            changes);
    }

    public static WebServiceRelease ApplyCompletion(
        WebServiceRelease release,
        string resourceDeploymentId,
        long resourceRevision,
        long deploymentGeneration,
        bool succeeded,
        string? failureCode,
        string? failureMessage,
        DateTime completedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(release);
        var deployment = release.Deployment;
        if (release.Outcome is not WebServiceReleaseOutcome.Pending ||
            deployment.Outcome is not WebServiceReleaseDeploymentOutcome.Pending ||
            deployment.ResourceDeploymentId != resourceDeploymentId ||
            deployment.ResourceRevision != resourceRevision || deployment.DeploymentGeneration != deploymentGeneration)
            return release;

        var completed = deployment with
        {
            Outcome = succeeded
                ? WebServiceReleaseDeploymentOutcome.Succeeded
                : WebServiceReleaseDeploymentOutcome.Failed,
            CompletedAtUtc = WebServiceFactory.Utc(completedAtUtc),
            FailureCode = succeeded ? null : failureCode,
            FailureMessage = succeeded ? null : failureMessage,
        };
        return release with
        {
            Deployment = completed,
            Outcome = ToReleaseOutcome(completed.Outcome),
            CompletedAtUtc = completed.CompletedAtUtc,
            FailureMessage = completed.FailureMessage,
        };
    }

    private static WebServiceReleaseOutcome ToReleaseOutcome(WebServiceReleaseDeploymentOutcome outcome) =>
        outcome switch
        {
            WebServiceReleaseDeploymentOutcome.Pending => WebServiceReleaseOutcome.Pending,
            WebServiceReleaseDeploymentOutcome.Succeeded => WebServiceReleaseOutcome.Succeeded,
            WebServiceReleaseDeploymentOutcome.Failed => WebServiceReleaseOutcome.Failed,
            _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown deployment outcome."),
        };

    public sealed record CreateOptions(
        string Id,
        DateTime RequestedAtUtc
    );
}
