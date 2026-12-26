// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using Pole.Multitenancy.Primitives;
using Pole.Workloads;

namespace Pole.Features.SourceBuilds.Domain;

public sealed record SourceBuildRecipe(
    string Dockerfile
)
{
    public static SourceBuildRecipe Create(string dockerfile)
    {
        if (string.IsNullOrWhiteSpace(dockerfile) || dockerfile.Length > 100_000)
            throw new ArgumentException("A bounded executable Dockerfile is required.", nameof(dockerfile));

        return new SourceBuildRecipe(dockerfile);
    }
}

public sealed record SourceBuildArtifact(
    string Reference,
    string Digest
);

public static class SourceBuildArtifactFactory
{
    public static SourceBuildArtifact Create(string reference, string digest)
    {
        if (string.IsNullOrWhiteSpace(reference))
            throw new ArgumentException("A non-empty image reference is required.", nameof(reference));
        if (string.IsNullOrWhiteSpace(digest))
            throw new ArgumentException("A non-empty image digest is required.", nameof(digest));

        return new SourceBuildArtifact(reference, digest);
    }
}

/// <summary>
///     How a WebService is built from source. <see cref="ResourceGroupId" /> is the WebService's group, copied from its
///     admission in the transaction that inserts the configuration; it never changes, so the configuration stays
///     authorized in that group.
/// </summary>
public sealed record SourceBuildConfiguration(
    [property: BsonId]
    [property: BsonRepresentation(BsonType.ObjectId)]
    string Id,
    string TenantId,
    string ResourceGroupId,
    string TechnicalName,
    string SourceRepositoryId,
    string WebServiceId,
    SourceBuildRecipe Recipe,
    long Revision,
    long ReferenceFence,
    long BuildGeneration,
    SourceBuildConfigurationOrigin Origin,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc
) : IResourceGroupOwned;

[BsonDiscriminator(RootClass = true)]
[BsonKnownTypes(typeof(ManualSourceBuildConfigurationOrigin), typeof(GitSourceBuildConfigurationOrigin))]
public closed record SourceBuildConfigurationOrigin;

public sealed record ManualSourceBuildConfigurationOrigin(
    string UserId
) : SourceBuildConfigurationOrigin;

public sealed record GitSourceBuildConfigurationOrigin(
    string SourceId,
    string RunId
) : SourceBuildConfigurationOrigin;

public static class SourceBuildConfigurationFactory
{
    public static CreateOptions DefaultOptions => new(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow);

    public static SourceBuildConfiguration Create(
        string tenantId,
        string resourceGroupId,
        string technicalName,
        string sourceRepositoryId,
        string webServiceId,
        SourceBuildRecipe recipe,
        SourceBuildConfigurationOrigin origin,
        CreateOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceGroupId);
        if (!ResourceTechnicalName.IsValid(technicalName))
            throw new ArgumentException("A valid technical name is required.", nameof(technicalName));

        return new SourceBuildConfiguration(
            options.Id,
            tenantId,
            resourceGroupId,
            technicalName,
            sourceRepositoryId,
            webServiceId,
            SourceBuildRecipe.Create(recipe.Dockerfile),
            1,
            0,
            0,
            origin,
            options.CreatedAtUtc,
            options.CreatedAtUtc);
    }

    public sealed record CreateOptions(
        string Id,
        DateTime CreatedAtUtc
    );
}

/// <summary>
///     One build with immutable inputs. <see cref="ResourceGroupId" /> is its configuration's group, which is the group of
///     the WebService it builds for; it never changes, so build history stays readable there after the WebService is
///     deleted.
/// </summary>
/// <param name="CommitTitle">The first line of the commit message, or null when the provider gave none.</param>
/// <param name="BuildStartedAtUtc">
///     When the latest attempt left the queue. Null while the build waits, and for builds stored without it.
/// </param>
/// <param name="BuildFinishedAtUtc">
///     When the build itself ended, with an image or with a failure. The deployment of that image comes later and does not
///     change it.
/// </param>
public sealed record SourceBuildJob(
    [property: BsonId]
    [property: BsonRepresentation(BsonType.ObjectId)]
    string Id,
    string TenantId,
    string ResourceGroupId,
    string ConfigurationId,
    string SourceRepositoryId,
    string WebServiceId,
    string Branch,
    string CommitSha,
    SourceBuildInputVersion InputVersion,
    long PromotionFence,
    SourceBuildExecution Execution,
    SourceBuildRecipe Recipe,
    SourceBuildTrigger Trigger,
    SourceBuildJobState State,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    [property: BsonIgnoreIfNull] string? CommitTitle,
    [property: BsonIgnoreIfNull] DateTime? BuildStartedAtUtc,
    [property: BsonIgnoreIfNull] DateTime? BuildFinishedAtUtc
) : IResourceGroupOwned
{
    public const int MaximumCommitTitleLength = 200;
}

public sealed record SourceBuildInputVersion(
    long ConfigurationRevision,
    long RepositoryRevision,
    long Generation
);

[BsonDiscriminator(RootClass = true)]
[BsonKnownTypes(typeof(ManualSourceBuildTrigger))]
public abstract record SourceBuildTrigger;

public sealed record ManualSourceBuildTrigger(
    string UserId,
    string? Email
) : SourceBuildTrigger;

public enum SourceBuildPhase
{
    Queued,
    Cloning,
    Analyzing,
    Building,
    Pushing,
    Deploying,
}

[BsonDiscriminator(RootClass = true)]
[BsonKnownTypes(
    typeof(QueuedSourceBuild),
    typeof(CloningSourceBuild),
    typeof(AnalyzingSourceBuild),
    typeof(BuildingSourceBuild),
    typeof(PushingSourceBuild),
    typeof(DeployingSourceBuild),
    typeof(SucceededSourceBuild),
    typeof(FailedSourceBuild))]
public abstract record SourceBuildJobState;

public sealed record QueuedSourceBuild(
    DateTime QueuedAtUtc
) : SourceBuildJobState;

public sealed record CloningSourceBuild(
    DateTime StartedAtUtc
) : SourceBuildJobState;

public sealed record AnalyzingSourceBuild(
    DateTime StartedAtUtc
) : SourceBuildJobState;

public sealed record BuildingSourceBuild(
    DateTime StartedAtUtc
) : SourceBuildJobState;

public sealed record PushingSourceBuild(
    DateTime StartedAtUtc,
    SourceBuildArtifact Artifact
) : SourceBuildJobState;

public sealed record DeployingSourceBuild(
    DateTime StartedAtUtc,
    SourceBuildArtifact Artifact,
    string ReleaseId
) : SourceBuildJobState;

public sealed record SucceededSourceBuild(
    DateTime CompletedAtUtc,
    SourceBuildArtifact Artifact,
    string ReleaseId
) : SourceBuildJobState;

public sealed record FailedSourceBuild(
    DateTime FailedAtUtc,
    [property: BsonRepresentation(BsonType.String)]
    SourceBuildPhase Phase,
    string Code,
    string Message
) : SourceBuildJobState;

public static class SourceBuildJobFactory
{
    public static CreateOptions DefaultOptions => new(ObjectId.GenerateNewId().ToString(), DateTime.UtcNow);

    public static SourceBuildJob CreateManual(
        string tenantId,
        string resourceGroupId,
        string configurationId,
        string sourceRepositoryId,
        string webServiceId,
        string branch,
        string commitSha,
        SourceBuildInputVersion inputVersion,
        SourceBuildRecipe recipe,
        string userId,
        string? email,
        CreateOptions options,
        string? commitTitle = null) => new(
        options.Id,
        tenantId,
        string.IsNullOrWhiteSpace(resourceGroupId)
            ? throw new ArgumentException("A resource group is required.", nameof(resourceGroupId))
            : resourceGroupId,
        configurationId,
        sourceRepositoryId,
        webServiceId,
        branch,
        commitSha,
        inputVersion,
        0,
        new AvailableSourceBuildExecution(0),
        recipe,
        new ManualSourceBuildTrigger(userId, email),
        new QueuedSourceBuild(options.CreatedAtUtc),
        options.CreatedAtUtc,
        options.CreatedAtUtc,
        Bounded(commitTitle),
        null,
        null);

    private static string? Bounded(string? commitTitle)
    {
        if (string.IsNullOrWhiteSpace(commitTitle))
            return null;
        if (commitTitle.Length <= SourceBuildJob.MaximumCommitTitleLength)
            return commitTitle;

        // Half of a surrogate pair is not valid text, and MongoDB refuses it.
        var end = SourceBuildJob.MaximumCommitTitleLength;
        return commitTitle[..(char.IsHighSurrogate(commitTitle[end - 1]) ? end - 1 : end)];
    }

    public sealed record CreateOptions(
        string Id,
        DateTime CreatedAtUtc
    );
}

public static class SourceBuildJobTransitions
{
    public static SourceBuildJob StartCloning(this SourceBuildJob job, DateTime occurredAtUtc) =>
        Transition<QueuedSourceBuild>(job, new CloningSourceBuild(occurredAtUtc), occurredAtUtc) with
        {
            BuildStartedAtUtc = occurredAtUtc, BuildFinishedAtUtc = null,
        };

    public static SourceBuildJob StartAnalyzing(this SourceBuildJob job, DateTime occurredAtUtc) =>
        Transition<CloningSourceBuild>(job, new AnalyzingSourceBuild(occurredAtUtc), occurredAtUtc);

    public static SourceBuildJob StartBuilding(this SourceBuildJob job, DateTime occurredAtUtc) =>
        Transition<AnalyzingSourceBuild>(job, new BuildingSourceBuild(occurredAtUtc), occurredAtUtc);

    public static SourceBuildJob StartPushing(
        this SourceBuildJob job,
        SourceBuildArtifact artifact,
        DateTime occurredAtUtc)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        return Transition<BuildingSourceBuild>(
                job,
                new PushingSourceBuild(
                    occurredAtUtc,
                    SourceBuildArtifactFactory.Create(artifact.Reference, artifact.Digest)),
                occurredAtUtc) with
            {
                BuildFinishedAtUtc = occurredAtUtc,
            };
    }

    public static SourceBuildJob StartDeploying(
        this SourceBuildJob job,
        SourceBuildArtifact artifact,
        string releaseId,
        DateTime occurredAtUtc)
    {
        if (job.State is not PushingSourceBuild pushing)
            return InvalidTransition(job, nameof(PushingSourceBuild));

        ArgumentNullException.ThrowIfNull(artifact);
        var promotedArtifact = SourceBuildArtifactFactory.Create(artifact.Reference, artifact.Digest);
        if (pushing.Artifact != promotedArtifact)
            throw new ArgumentException("Promotion must retain the built artifact.", nameof(artifact));

        return job with
        {
            State = new DeployingSourceBuild(occurredAtUtc, promotedArtifact, releaseId),
            UpdatedAtUtc = occurredAtUtc,
        };
    }

    public static SourceBuildJob Succeed(this SourceBuildJob job, DateTime occurredAtUtc)
    {
        if (job.State is not DeployingSourceBuild deploying)
            return InvalidTransition(job, nameof(DeployingSourceBuild));

        return job with
        {
            State = new SucceededSourceBuild(occurredAtUtc, deploying.Artifact, deploying.ReleaseId),
            UpdatedAtUtc = occurredAtUtc,
        };
    }

    public static SourceBuildJob Fail(
        this SourceBuildJob job,
        SourceBuildPhase phase,
        string code,
        string message,
        DateTime occurredAtUtc)
    {
        if (job.State is SucceededSourceBuild or FailedSourceBuild)
            return InvalidTransition(job, "an active build state");

        return job with
        {
            State = new FailedSourceBuild(occurredAtUtc, phase, code, message),
            UpdatedAtUtc = occurredAtUtc,
            // A failed deployment comes after the image was built, so it keeps the time when the build ended.
            BuildFinishedAtUtc = job.BuildFinishedAtUtc ?? (phase is SourceBuildPhase.Deploying ? null : occurredAtUtc),
        };
    }

    private static SourceBuildJob Transition<TExpected>(
        SourceBuildJob job,
        SourceBuildJobState nextState,
        DateTime occurredAtUtc)
        where TExpected : SourceBuildJobState
    {
        if (job.State is not TExpected)
            return InvalidTransition(job, typeof(TExpected).Name);

        return job with { State = nextState, UpdatedAtUtc = occurredAtUtc };
    }

    private static SourceBuildJob InvalidTransition(SourceBuildJob job, string expectedState) =>
        throw new InvalidOperationException(
            $"Build job {job.Id} cannot transition from {job.State.GetType().Name}; expected {expectedState}.");
}
